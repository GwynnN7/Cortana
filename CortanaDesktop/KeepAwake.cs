using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class KeepAwake
{
	private static readonly TimeSpan IpcTimeout = TimeSpan.FromSeconds(3);
	private static readonly SemaphoreSlim Changes = new(1, 1);
	private static volatile int _legacyMode; // 0 = unknown, 1 = modern (getMode), 2 = legacy (isEnabled)

	public static async Task<bool> Available() =>
		OperatingSystem.IsLinux() && (await SystemdIdleInhibitor.Available() || await ReadState() is not null);

	public static async Task<bool?> IsEnabled()
	{
		if (!OperatingSystem.IsLinux()) return null;
		ProcessOutput unit = await SystemdIdleInhibitor.Find(activeOnly: true);
		if (SystemdIdleInhibitor.Found(unit)) return true;
		if (await ReadState() is { } state) return state.Mode == "2";
		return await SystemdIdleInhibitor.Available() ? false : null;
	}

	private sealed record Inhibitor(string Mode, bool Legacy);

	public static async Task<AgentReply> Execute(string id, string argument)
	{
		AgentReply Reply(DesktopCommandStatus status, string message) => new(Wire.Reply, id, message, status);
		string? mode = argument.Trim().ToLowerInvariant() switch
		{
			"" or "on" => "2",
			"off" => "0",
			_ => null
		};
		if (mode is null) return Reply(DesktopCommandStatus.Failed, "Use On or Off for Keep Awake");
		if (!OperatingSystem.IsLinux())
			return Reply(DesktopCommandStatus.Unsupported, "Keep Awake requires Linux");

		if (!await Changes.WaitAsync(IpcTimeout + IpcTimeout))
			return Reply(DesktopCommandStatus.TimedOut, "The previous Keep Awake command is still running");
		try
		{
			bool enable = mode == "2";
			Task<Inhibitor?> caelestia = ReadState();
			ProcessOutput unit = await SystemdIdleInhibitor.Find(activeOnly: enable);
			bool found = SystemdIdleInhibitor.Found(unit);
			Inhibitor? before = await caelestia;

			if (enable && found)
				return Reply(DesktopCommandStatus.Completed, "Keep Awake is on via systemd");

			if (!enable && unit.TimedOut)
				return Reply(DesktopCommandStatus.TimedOut, "Could not check the systemd idle inhibitor in time");

			if (!enable && found)
			{
				ProcessOutput stopped = await SystemdIdleInhibitor.Stop();
				if (stopped.TimedOut)
					return Reply(DesktopCommandStatus.TimedOut, "The systemd idle inhibitor did not stop in time");
				if (stopped.ExitCode != 0)
					return Reply(DesktopCommandStatus.Failed, "Could not stop the systemd idle inhibitor");
			}

			if (before is null)
			{
				if (!found && !await SystemdIdleInhibitor.Available())
					return Reply(DesktopCommandStatus.Unsupported, "Caelestia and systemd idle controls are unavailable");
				if (!enable) return Reply(DesktopCommandStatus.Completed, "Keep Awake is off");

				ProcessOutput started = await SystemdIdleInhibitor.Start();
				if (started.TimedOut)
					return Reply(DesktopCommandStatus.TimedOut, "The systemd idle inhibitor did not start in time");
				if (started.ExitCode != 0 && !SystemdIdleInhibitor.Found(await SystemdIdleInhibitor.Find(activeOnly: true)))
					return Reply(DesktopCommandStatus.Failed, "Could not start the systemd idle inhibitor");
				return Reply(DesktopCommandStatus.Completed, "Keep Awake is on via systemd");
			}

			if (before.Mode == mode)
				return Reply(DesktopCommandStatus.Completed, mode == "2" ? "Keep Awake is on" : "Keep Awake is off");

			string command = before.Legacy ? (mode == "2" ? "enable" : "disable") : $"setMode {mode}";
			ProcessOutput result = await Call(command);
			if (result.TimedOut)
				return Reply(DesktopCommandStatus.TimedOut, "The Caelestia idle inhibitor did not respond");
			if (result.ExitCode != 0)
				return Reply(DesktopCommandStatus.Failed, "Could not reach the Caelestia idle inhibitor");
			if ((await ReadState())?.Mode != mode)
				return Reply(DesktopCommandStatus.Failed, "Could not confirm the requested Caelestia idle mode");

			return Reply(DesktopCommandStatus.Completed, mode == "2" ? "Keep Awake is on" : "Keep Awake is off");
		}
		finally
		{
			Changes.Release();
		}
	}

	private static async Task<Inhibitor?> ReadState()
	{
		if (!Caelestia.Available) return null;

		if (_legacyMode == 2)
		{
			ProcessOutput legacy = await Call("isEnabled");
			if (!legacy.TimedOut && legacy.ExitCode == 0 && bool.TryParse(legacy.StandardOutput.Trim(), out bool enabled))
				return new(enabled ? "2" : "0", true);
			if (legacy.TimedOut) return null;
		}

		ProcessOutput result = await Call("getMode");
		string mode = result.StandardOutput.Trim();
		if (!result.TimedOut && result.ExitCode == 0 && mode is "0" or "1" or "2")
		{
			_legacyMode = 1;
			return new(mode, false);
		}
		if (result.TimedOut || _legacyMode == 2) return null;

		result = await Call("isEnabled");
		if (!result.TimedOut && result.ExitCode == 0 && bool.TryParse(result.StandardOutput.Trim(), out bool legacyEnabled))
		{
			_legacyMode = 2;
			return new(legacyEnabled ? "2" : "0", true);
		}
		return null;
	}

	private static Task<ProcessOutput> Call(string command) =>
		Caelestia.Call($"idleInhibitor {command}", IpcTimeout);
}
