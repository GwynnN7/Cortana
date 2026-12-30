using System.ComponentModel;
using System.Diagnostics;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class SystemdIdleInhibitor
{
	private const string Unit = "cortana-keep-awake.service";
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromSeconds(60);

	private static readonly string? SystemctlPath = Caelestia.ResolveExecutable("systemctl");
	private static readonly string? SystemdRunPath = Caelestia.ResolveExecutable("systemd-run");
	private static readonly string? SystemdNotifyPath = Caelestia.ResolveExecutable("systemd-notify");
	private static readonly string? SystemdInhibitPath = Caelestia.ResolveExecutable("systemd-inhibit");

	private static readonly Lock AvailabilityGate = new();
	private static bool? _available;
	private static long _availableCheckedTickMs;

	public static async Task<bool> Available()
	{
		if (SystemctlPath is null || SystemdRunPath is null || SystemdNotifyPath is null || SystemdInhibitPath is null)
			return false;

		long now = Environment.TickCount64;
		lock (AvailabilityGate)
		{
			if (_available == true) return true;
			if (_available == false && now - _availableCheckedTickMs < NegativeCacheDuration.TotalMilliseconds)
				return false;
		}

		ProcessOutput manager = await RunDirect(SystemctlPath, ["--user", "show", "--property=Version", "--value"]);
		if (manager.TimedOut || manager.ExitCode != 0)
		{
			CacheAvailability(false);
			return false;
		}

		ProcessOutput inhibit = await RunDirect(SystemdInhibitPath, ["--list", "--no-pager"]);
		bool ok = !inhibit.TimedOut && inhibit.ExitCode == 0;
		CacheAvailability(ok);
		return ok;
	}

	private static void CacheAvailability(bool value)
	{
		lock (AvailabilityGate)
		{
			_available = value;
			_availableCheckedTickMs = Environment.TickCount64;
		}
	}

	public static Task<ProcessOutput> Find(bool activeOnly)
	{
		if (SystemctlPath is null)
			return Task.FromResult(new ProcessOutput(127, "", "", Truncated: false, TimedOut: false));

		string[] args = activeOnly
			? ["--user", "list-units", "--all", "--plain", "--no-legend", "--no-pager", "--state=active", Unit]
			: ["--user", "list-units", "--all", "--plain", "--no-legend", "--no-pager", Unit];
		return RunDirect(SystemctlPath, args);
	}

	// systemd-inhibit starts its child only after acquiring the lock. The user manager
	// keeps the lock holder alive after a standalone CLI invocation exits.
	public static Task<ProcessOutput> Start()
	{
		if (SystemdRunPath is null)
			return Task.FromResult(new ProcessOutput(127, "", "", Truncated: false, TimedOut: false));

		return RunDirect(SystemdRunPath, [
			"--user", "--quiet", "--collect", $"--unit={Unit}", "--service-type=notify",
			"--property=NotifyAccess=all", "--property=TimeoutStartSec=3s", "--property=TimeoutStopSec=3s",
			"systemd-inhibit", "--no-ask-password", "--what=idle:sleep", "--mode=block", "--who=Cortana", "--why=Keep Awake",
			"/bin/sh", "-c", "systemd-notify --ready && exec sleep infinity"
		]);
	}

	public static Task<ProcessOutput> Stop()
	{
		if (SystemctlPath is null)
			return Task.FromResult(new ProcessOutput(127, "", "", Truncated: false, TimedOut: false));

		return RunDirect(SystemctlPath, ["--user", "stop", Unit]);
	}

	public static bool Found(ProcessOutput result) =>
		!result.TimedOut && result.ExitCode == 0 && result.StandardOutput.TrimStart().StartsWith(Unit + " ", StringComparison.Ordinal);

	private static async Task<ProcessOutput> RunDirect(string executable, string[] arguments)
	{
		var start = new ProcessStartInfo(executable)
		{
			UseShellExecute = false,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};
		foreach (string arg in arguments) start.ArgumentList.Add(arg);

		try
		{
			return await Shell.Capture(start, Timeout);
		}
		catch (Win32Exception)
		{
			return new ProcessOutput(127, "", "", Truncated: false, TimedOut: false);
		}
	}
}
