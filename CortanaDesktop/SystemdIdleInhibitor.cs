using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class SystemdIdleInhibitor
{
	private const string Unit = "cortana-keep-awake.service";
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

	public static async Task<bool> Available()
	{
		ProcessOutput result = await Run("command -v systemd-run >/dev/null && command -v systemd-notify >/dev/null"
			+ " && systemctl --user show --property=Version --value >/dev/null"
			+ " && systemd-inhibit --list --no-pager >/dev/null");
		return !result.TimedOut && result.ExitCode == 0;
	}

	public static Task<ProcessOutput> Find(bool activeOnly) =>
		Run($"systemctl --user list-units --all --plain --no-legend --no-pager {(activeOnly ? "--state=active " : "")}{Unit}");

	// systemd-inhibit starts its child only after acquiring the lock. The user manager
	// keeps the lock holder alive after a standalone CLI invocation exits.
	public static Task<ProcessOutput> Start() =>
		Run($"systemd-run --user --quiet --collect --unit={Unit} --service-type=notify"
			+ " --property=NotifyAccess=all --property=TimeoutStartSec=3s --property=TimeoutStopSec=3s"
			+ " systemd-inhibit --no-ask-password --what=idle:sleep --mode=block --who=Cortana --why='Keep Awake'"
			+ " /bin/sh -c 'systemd-notify --ready && exec sleep infinity'");

	public static Task<ProcessOutput> Stop() => Run($"systemctl --user stop {Unit}");

	public static bool Found(ProcessOutput result) =>
		!result.TimedOut && result.ExitCode == 0 && result.StandardOutput.TrimStart().StartsWith(Unit + " ", StringComparison.Ordinal);

	private static Task<ProcessOutput> Run(string command) =>
		Shell.Capture(Shell.StartInfo(command, redirectStdout: true), Timeout);
}
