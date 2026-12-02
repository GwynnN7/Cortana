using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class KeepAwake
{
	private static readonly TimeSpan IpcTimeout = TimeSpan.FromSeconds(3);
	private static readonly SemaphoreSlim Changes = new(1, 1);
	private const string Ipc = "caelestia shell idleInhibitor";

	public static async Task<bool> Available() => OperatingSystem.IsLinux()
		&& await Shell.Capture(Shell.StartInfo("command -v caelestia", redirectStdout: true), IpcTimeout)
			is { ExitCode: 0, TimedOut: false };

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
			ProcessOutput result = await Call($"setMode {mode}");
			if (result.TimedOut)
				return Reply(DesktopCommandStatus.TimedOut, "The Caelestia idle inhibitor did not respond");
			if (result.ExitCode != 0)
				return Reply(DesktopCommandStatus.Failed, "Could not reach the Caelestia idle inhibitor");
			if (await ReadMode() != mode)
				return Reply(DesktopCommandStatus.Failed, "Could not confirm the requested Caelestia idle mode");

			return Reply(DesktopCommandStatus.Completed, mode == "2" ? "Keep Awake is on" : "Keep Awake is off");
		}
		finally
		{
			Changes.Release();
		}
	}

	private static async Task<string?> ReadMode()
	{
		ProcessOutput result = await Call("getMode");
		string mode = result.StandardOutput.Trim();
		return !result.TimedOut && result.ExitCode == 0 && mode is "0" or "1" or "2" ? mode : null;
	}

	private static Task<ProcessOutput> Call(string command) =>
		Shell.Capture(Shell.StartInfo($"{Ipc} {command}", redirectStdout: true), IpcTimeout);
}
