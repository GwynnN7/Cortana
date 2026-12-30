using System.ComponentModel;
using System.Diagnostics;
using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal sealed class DesktopReminder(
	Func<IReadOnlyList<string>, TimeSpan, Task<ProcessOutput>> run, TimeProvider clock, bool supported)
{
	public static DesktopReminder Local { get; } = new(RunNotifySend, TimeProvider.System, OperatingSystem.IsLinux());

	public async Task<bool> Available()
	{
		if (!supported) return false;
		try
		{
			ProcessOutput help = await run(["--help"], TimeSpan.FromSeconds(2));
			return help.ExitCode == 0 && !help.TimedOut && help.Text.Contains("--action", StringComparison.Ordinal);
		}
		catch (Win32Exception)
		{
			return false;
		}
	}

	public async Task<AgentReply> Show(AgentCommand command)
	{
		AgentReply Reply(DesktopCommandStatus status, string message) => new(Wire.ReminderResult, command.Id, message, status);
		if (!supported) return Reply(DesktopCommandStatus.Unsupported, "Desktop reminder actions are unavailable");
		if (string.IsNullOrWhiteSpace(command.Argument)) return Reply(DesktopCommandStatus.Failed, "No reminder text was supplied");
		DateTimeOffset now = clock.GetUtcNow();
		if (command.ExpiresAt is not { } expiry || expiry <= now || expiry - now > TimeSpan.FromMinutes(1))
			return Reply(DesktopCommandStatus.Expired, "The reminder expired");

		TimeSpan remaining = expiry - now;
		try
		{
			ProcessOutput result = await run(
				["--wait", "--action=done=Done", $"--expire-time={(int)remaining.TotalMilliseconds}", "--app-name=Cortana", $"--icon={DesktopTray.PortraitPath}",
					"--", "Cortana reminder", command.Argument], remaining);
			if (result.TimedOut || clock.GetUtcNow() >= expiry)
				return Reply(DesktopCommandStatus.Expired, "The reminder expired");
			if (result.ExitCode != 0) return Reply(DesktopCommandStatus.Failed, "The desktop could not show the reminder");

			return result.StandardOutput.Trim() == "done"
				? Reply(DesktopCommandStatus.Completed, "Desktop reminder acknowledged")
				: Reply(DesktopCommandStatus.Dismissed, "Desktop reminder closed without acknowledgment");
		}
		catch (Win32Exception)
		{
			return Reply(DesktopCommandStatus.Unsupported, "notify-send is unavailable");
		}
		catch (Exception ex)
		{
			return Reply(DesktopCommandStatus.Failed, $"Desktop reminder failed: {ex.Message}");
		}
	}

	private static Task<ProcessOutput> RunNotifySend(IReadOnlyList<string> arguments, TimeSpan timeout)
	{
		var start = new ProcessStartInfo("notify-send")
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		foreach (string argument in arguments) start.ArgumentList.Add(argument);
		return Shell.Capture(start, timeout);
	}
}
