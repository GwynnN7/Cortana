using System.Runtime.InteropServices;
using System.Diagnostics;
using System.ComponentModel;
using CortanaLib.Primitives;
using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaDesktop;

/// Everything the agent can do to this machine
internal static class DesktopOs
{
	private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(18);
	private static readonly bool OnWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

	public static Task<AgentReply> ExecuteMedia(string id, ComputerCommand command) => MediaControl.Local.Execute(id, command);

	public static Task<AgentReply> ExecuteAudio(string id, ComputerCommand command, string argument) => AudioControl.Local.Execute(id, command, argument);

	public static async Task<bool> CanLockScreen()
	{
		if (OnWindows) return true;
		ProcessOutput caelestia = await Caelestia.Call("lock isLocked", TimeSpan.FromSeconds(2));
		if (!caelestia.TimedOut && caelestia.ExitCode == 0) return true;
		ProcessOutput loginctl = await Shell.Capture(Shell.StartInfo("command -v loginctl >/dev/null", redirectStdout: true), TimeSpan.FromSeconds(2));
		return !loginctl.TimedOut && loginctl.ExitCode == 0;
	}

	public static async Task<string> Execute(ComputerCommand command, string argument)
	{
		return command switch
		{
			ComputerCommand.Shutdown => await Run(OnWindows ? "shutdown /s /f /t 0" : "systemctl poweroff"),
			ComputerCommand.Reboot => await Run(OnWindows ? "shutdown /r /f /t 0" : "systemctl reboot"),
			ComputerCommand.Suspend => await Run(OnWindows ? "rundll32.exe powrprof.dll,SetSuspendState 0,1,0" : "systemctl suspend -i"),
			ComputerCommand.SwapOS => await SwapOs(),
			ComputerCommand.Notify => await Notify(argument),
			ComputerCommand.RunShellCommand => string.IsNullOrWhiteSpace(argument) ? "No command given" : await Run(argument),
			ComputerCommand.LaunchApplication => await Launch(argument),
			ComputerCommand.CloseApplication => await Close(argument),
			ComputerCommand.SetActivityDetail => Activity.SetDetail(argument),
			ComputerCommand.ListProcesses => ListProcesses(argument),
			ComputerCommand.LockScreen => await LockScreen(),
			_ => $"Unknown command '{command}'"
		};
	}

	private static async Task<string> LockScreen()
	{
		if (OnWindows) return await Run("rundll32.exe user32.dll,LockWorkStation");
		ProcessOutput caelestia = await Caelestia.Call("lock lock", TimeSpan.FromSeconds(3));
		if (!caelestia.TimedOut && caelestia.ExitCode == 0) return "Screen locked";
		return await Run("loginctl lock-session");
	}

	private static string ListProcesses(string wanted)
	{
		var matches = new List<(int Id, string Name)>();
		string filter = wanted.Trim();
		foreach (Process process in Process.GetProcesses())
		{
			using (process)
			try
			{
				string name = process.ProcessName;
				if (name.Contains(filter, StringComparison.OrdinalIgnoreCase)) matches.Add((process.Id, name));
			}
			catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
		}

		return matches.Count == 0 ? "No matching processes" : string.Join('\n',
			matches.OrderBy(match => match.Name, StringComparer.OrdinalIgnoreCase).ThenBy(match => match.Id)
				.Take(80).Select(match => $"{match.Id} {match.Name}"));
	}

	private static Task<string> SwapOs() =>
		Run(OnWindows ? "shutdown /r /f /t 0" : "sudo efibootmgr --bootnext 0000 && systemctl reboot");

	/// On Linux this goes through the `cortana notify` wrapper
	private static Task<string> Notify(string text)
	{
		string escaped = text.Replace("'", "");
		string icon = DesktopTray.PortraitPath.Replace("'", "'\"'\"'");

		return Run(OnWindows
			? $"msg * \"{text.Replace("\"", "")}\""
			: $"if command -v cortana >/dev/null 2>&1; then printf '%s' '{escaped}' | cortana notify -t Cortana; " +
			  $"else notify-send -i '{icon}' -a cortana Cortana '{escaped}'; fi");
	}

	private static async Task<string> Launch(string application)
	{
		if (string.IsNullOrWhiteSpace(application)) return "No application given";

		string requested = application.Trim();
		string binary = requested.Split(' ')[0];

		if (OnWindows) return await Run($"start \"\" {requested}");

		string? resolved = await Resolve(binary);
		if (resolved == null) return $"I could not find anything called '{binary}' on this machine";

		string arguments = requested.Length > binary.Length ? requested[binary.Length..] : "";

		// Detached, with its own session, so it survives the agent restarting
		await Run($"mkdir -p ~/.cache; setsid -f {resolved}{arguments} >>~/.cache/cortana-launch.log 2>&1");
		return $"Launched {resolved}";
	}

	private static async Task<string> Close(string application)
	{
		if (string.IsNullOrWhiteSpace(application)) return "No application given";
		string trimmed = application.Trim();
		bool force = trimmed.StartsWith("force:", StringComparison.OrdinalIgnoreCase);
		string target = force ? trimmed[6..].Trim() : trimmed;
		if (target.Length == 0) return "No application given";

		if (OnWindows) return await Run($"taskkill /IM {target}.exe /F");

		string running = await Run("ps -eo comm= | sort -u");
		string[] processes = running.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		string? match = BestMatch(target, processes);
		if (match == null) return $"Nothing that looks like '{target}' is running";

		string signal = force ? "-KILL" : "-TERM";
		string escaped = match.Replace("'", "'\"'\"'");
		await Run($"pkill {signal} -x '{escaped}'");
		return force ? $"Force closed {match}" : $"Closed {match}";
	}

	/// Exact name first, then a prefix or contains, then a small edit distance for typos
	private static async Task<string?> Resolve(string binary)
	{
		string check = await Run($"command -v {binary} >/dev/null 2>&1 && echo found || echo missing");
		if (check.Contains("found", StringComparison.Ordinal)) return binary;

		string listing = await Run("compgen -c 2>/dev/null | sort -u");
		string[] candidates = listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		return BestMatch(binary, candidates);
	}

	public static string? BestMatch(string wanted, IReadOnlyList<string> candidates)
	{
		if (candidates.Count == 0) return null;

		string needle = wanted.ToLowerInvariant();

		string? exact = candidates.FirstOrDefault(candidate => candidate.Equals(needle, StringComparison.OrdinalIgnoreCase));
		if (exact != null) return exact;

		string? prefix = candidates
			.Where(candidate => candidate.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
			.MinBy(candidate => candidate.Length);
		if (prefix != null) return prefix;

		string? contains = candidates
			.Where(candidate => candidate.Contains(needle, StringComparison.OrdinalIgnoreCase))
			.MinBy(candidate => candidate.Length);
		if (contains != null) return contains;

		// One edit per four characters for typos
		int tolerance = Math.Max(1, needle.Length / 4);
		return candidates
			.Select(candidate => (Candidate: candidate, Distance: Distance(needle, candidate.ToLowerInvariant())))
			.Where(entry => entry.Distance <= tolerance)
			.OrderBy(entry => entry.Distance)
			.ThenBy(entry => entry.Candidate.Length)
			.Select(entry => entry.Candidate)
			.FirstOrDefault();
	}

	private static int Distance(string left, string right)
	{
		int[] previous = [.. Enumerable.Range(0, right.Length + 1)];
		int[] current = new int[right.Length + 1];

		for (var i = 1; i <= left.Length; i++)
		{
			current[0] = i;

			for (var j = 1; j <= right.Length; j++)
				current[j] = Math.Min(
					Math.Min(previous[j] + 1, current[j - 1] + 1),
					previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));

			(previous, current) = (current, previous);
		}

		return previous[right.Length];
	}

	private static Task<string> Run(string command) =>
		OnWindows ? RunWindows(command) : Shell.Run(command, CommandTimeout);

	private static async Task<string> RunWindows(string command)
	{
		var info = new System.Diagnostics.ProcessStartInfo
		{
			FileName = "cmd.exe",
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		info.ArgumentList.Add("/C");
		info.ArgumentList.Add(command);

		using var process = new System.Diagnostics.Process { StartInfo = info };
		process.Start();

		string output = await process.StandardOutput.ReadToEndAsync();
		string errors = await process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();

		string text = (output + errors).Trim();
		return text.Length == 0 ? "(no output)" : text;
	}
}
