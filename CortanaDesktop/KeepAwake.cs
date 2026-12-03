using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class KeepAwake
{
	private static readonly TimeSpan IpcTimeout = TimeSpan.FromSeconds(3);
	private static readonly SemaphoreSlim Changes = new(1, 1);

	public static async Task<bool> Available() => OperatingSystem.IsLinux() && await ReadState() is not null;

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
			return Reply(DesktopCommandStatus.Unsupported, "Keep Awake requires the Caelestia shell on Linux");

		if (!await Changes.WaitAsync(IpcTimeout + IpcTimeout))
			return Reply(DesktopCommandStatus.TimedOut, "The previous Keep Awake command is still running");
		try
		{
			Inhibitor? before = await ReadState();
			if (before is null) return Reply(DesktopCommandStatus.Unsupported, "Caelestia’s idle controls are unavailable");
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
		ProcessOutput result = await Call("getMode");
		string mode = result.StandardOutput.Trim();
		if (!result.TimedOut && result.ExitCode == 0 && mode is "0" or "1" or "2") return new(mode, false);
		if (result.TimedOut) return null;

		result = await Call("isEnabled");
		return !result.TimedOut && result.ExitCode == 0 && bool.TryParse(result.StandardOutput.Trim(), out bool enabled)
			? new(enabled ? "2" : "0", true)
			: null;
	}

	private static Task<ProcessOutput> Call(string command) =>
		Caelestia.Call($"idleInhibitor {command}", IpcTimeout);
}
