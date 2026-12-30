using System.ComponentModel;
using System.Diagnostics;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class Caelestia
{
	private static readonly string? QsPath = ResolveExecutable("qs");
	private static readonly string? CliPath = ResolveExecutable("caelestia");
	private static volatile bool _preferCli;

	public static bool Available => QsPath is not null || CliPath is not null;

	public static async Task<ProcessOutput> Call(string command, TimeSpan timeout, CancellationToken token = default)
	{
		string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length == 0) return Missing();

		if (_preferCli)
		{
			ProcessOutput? cli = await RunCli(parts, timeout, token);
			if (cli is { ExitCode: 0 } or { TimedOut: true }) return cli;

			ProcessOutput? qs = await RunQs(parts, timeout, token);
			if (qs is { ExitCode: 0 }) _preferCli = false;
			return qs ?? cli ?? Missing();
		}

		ProcessOutput? primary = await RunQs(parts, timeout, token);
		if (primary is { ExitCode: 0 } or { TimedOut: true }) return primary;

		ProcessOutput? fallback = await RunCli(parts, timeout, token);
		if (fallback is { ExitCode: 0 }) _preferCli = true;
		return fallback ?? primary ?? Missing();
	}

	private static Task<ProcessOutput?> RunQs(string[] parts, TimeSpan timeout, CancellationToken token) =>
		QsPath is null ? Task.FromResult<ProcessOutput?>(null) : RunDirect(QsPath, parts, isQs: true, timeout, token);

	private static Task<ProcessOutput?> RunCli(string[] parts, TimeSpan timeout, CancellationToken token) =>
		CliPath is null ? Task.FromResult<ProcessOutput?>(null) : RunDirect(CliPath, parts, isQs: false, timeout, token);

	private static async Task<ProcessOutput?> RunDirect(string executable, string[] parts, bool isQs, TimeSpan timeout, CancellationToken token)
	{
		var start = new ProcessStartInfo(executable)
		{
			UseShellExecute = false,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};

		if (isQs)
		{
			// A user service can run without the display environment inherited by the shell.
			start.ArgumentList.Add("-c");
			start.ArgumentList.Add("caelestia");
			start.ArgumentList.Add("ipc");
			start.ArgumentList.Add("--any-display");
			start.ArgumentList.Add("call");
			foreach (string part in parts) start.ArgumentList.Add(part);
		}
		else
		{
			start.ArgumentList.Add("shell");
			foreach (string part in parts) start.ArgumentList.Add(part);
		}

		try
		{
			return await Shell.Capture(start, timeout, token);
		}
		catch (Win32Exception)
		{
			return null;
		}
	}

	internal static string? ResolveExecutable(string name)
	{
		string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		string localBin = Path.Combine(home, ".local", "bin");
		string current = CortanaEnvironment.Read("PATH", "");

		string candidate = Path.Combine(localBin, name);
		if (File.Exists(candidate)) return candidate;

		foreach (string dir in current.Split(':', StringSplitOptions.RemoveEmptyEntries))
		{
			string full = Path.Combine(dir, name);
			if (File.Exists(full)) return full;
		}

		return null;
	}

	private static ProcessOutput Missing() => new(127, "", "", Truncated: false, TimedOut: false);
}
