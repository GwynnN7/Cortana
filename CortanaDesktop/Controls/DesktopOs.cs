using System.Globalization;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;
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
			ComputerCommand.InspectProcess => InspectProcess(argument),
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
		if (!OnWindows)
		{
			string linux = ProcessMonitor.FormatProcessList(wanted);
			if (linux.Length > 0) return linux;
		}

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

	private static string InspectProcess(string target)
	{
		if (string.IsNullOrWhiteSpace(target)) return "Provide a PID or process name to inspect";
		if (OnWindows) return "Process inspection is only supported on Linux";

		ProcessDetails? details = ProcessMonitor.InspectProcess(target);
		if (details is null) return $"No running process matches '{target.Trim()}'";
		return JsonSerializer.Serialize(details, CortanaEnvironment.WireJson);
	}

	private static Task<string> SwapOs() =>
		Run(OnWindows ? "shutdown /r /f /t 0" : "sudo efibootmgr --bootnext 0000 && systemctl reboot");

	/// Sends a desktop notification directly via notify-send on Linux or msg on Windows.
	public static async Task<bool> SendNotification(string title, string text, string urgency = "normal")
	{
		if (OnWindows)
		{
			await Run($"msg * \"{text.Replace("\"", "")}\"");
			return true;
		}

		string icon = DesktopTray.PortraitPath;
		if (!File.Exists(icon) && Cli.ResolveRepoPath() is { } repo)
		{
			string fallback = Path.Combine(repo, "CortanaLib", "Storage", "cortana_round.png");
			if (File.Exists(fallback)) icon = fallback;
		}

		string level = urgency.ToLowerInvariant() switch
		{
			"low" or "normal" or "critical" => urgency.ToLowerInvariant(),
			_ => "normal"
		};

		var start = new ProcessStartInfo("notify-send")
		{
			UseShellExecute = false,
			RedirectStandardError = true
		};
		if (File.Exists(icon))
		{
			start.ArgumentList.Add("-i");
			start.ArgumentList.Add(icon);
		}
		start.ArgumentList.Add("-u");
		start.ArgumentList.Add(level);
		start.ArgumentList.Add("-a");
		start.ArgumentList.Add("cortana");
		start.ArgumentList.Add(title);
		start.ArgumentList.Add(text);

		try
		{
			using Process? process = Process.Start(start);
			if (process is null) return false;
			await process.WaitForExitAsync();
			return process.ExitCode == 0;
		}
		catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
		{
			return false;
		}
	}

	private static async Task<string> Notify(string argument)
	{
		string title = "Cortana";
		string body = argument;
		string urgency = "normal";

		if (argument.StartsWith('{'))
		{
			try
			{
				using JsonDocument doc = JsonDocument.Parse(argument);
				JsonElement root = doc.RootElement;
				if (root.TryGetProperty("body", out JsonElement bodyProp) && bodyProp.ValueKind == JsonValueKind.String)
				{
					body = bodyProp.GetString() ?? argument;
					if (root.TryGetProperty("title", out JsonElement titleProp) && titleProp.ValueKind == JsonValueKind.String
						&& !string.IsNullOrWhiteSpace(titleProp.GetString()))
						title = titleProp.GetString()!;
					if (root.TryGetProperty("urgency", out JsonElement urgencyProp) && urgencyProp.ValueKind == JsonValueKind.String
						&& !string.IsNullOrWhiteSpace(urgencyProp.GetString()))
						urgency = urgencyProp.GetString()!;
				}
			}
			catch (JsonException) { }
		}

		return await SendNotification(title, body, urgency) ? "(no output)" : "Could not send desktop notification";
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

		// Direct PID target ("pid:12345" or bare "12345") — reliable regardless of name truncation or spaces
		int pid = 0;
		bool isPid = target.StartsWith("pid:", StringComparison.OrdinalIgnoreCase)
			? int.TryParse(target[4..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pid)
			: int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out pid);

		if (isPid)
		{
			if (pid <= 1) return $"Refusing to close system PID {pid}";
			if (OnWindows) return await Run($"taskkill /PID {pid}{(force ? " /F" : "")}");

			string procDir = $"/proc/{pid}";
			if (!Directory.Exists(procDir)) return $"Process {pid} is not running";

			string label = pid.ToString(CultureInfo.InvariantCulture);
			try
			{
				string comm = File.ReadAllText(Path.Combine(procDir, "comm")).Trim();
				if (comm.Length > 0) label = $"{comm} ({pid})";
			}
			catch { }

			string signal = force ? "-KILL" : "-TERM";
			string cmd = force ? $"pkill -KILL -P {pid} 2>/dev/null || true; kill -KILL {pid}" : $"kill {signal} {pid}";
			ProcessOutput result = await Shell.Capture(Shell.StartInfo(cmd, redirectStdout: true), CommandTimeout);
			if (result.TimedOut) return $"Timed out closing {label}";
			if (result.ExitCode != 0 && Directory.Exists(procDir))
			{
				string err = result.Text.Trim();
				return err.Length > 0 ? $"Could not close {label}: {err}" : $"Could not close {label}";
			}
			return force ? $"Force closed {label}" : $"Closed {label}";
		}

		if (OnWindows) return await Run($"taskkill /IM {target}.exe{(force ? " /F" : "")}");

		// Name target: match against full /proc friendly name, comm, exe basename, and cmdline instead of truncated ps comm
		(string matchLabel, List<int> rootPids, List<int> allPids) = ProcessMonitor.FindMatchingPids(target);
		List<int> pidsToKill = force ? allPids : rootPids;
		if (pidsToKill.Count == 0) return $"Nothing that looks like '{target}' is running";

		string sig = force ? "-KILL" : "-TERM";
		string pidArgs = string.Join(' ', pidsToKill.Where(id => id > 1));
		if (pidArgs.Length == 0) return $"Nothing that looks like '{target}' is running";

		string killCmd = force
			? $"for p in {pidArgs}; do pkill -KILL -P \"$p\" 2>/dev/null || true; done; kill -KILL {pidArgs} 2>/dev/null || true"
			: $"kill {sig} {pidArgs}";
		ProcessOutput output = await Shell.Capture(Shell.StartInfo(killCmd, redirectStdout: true), CommandTimeout);
		if (output.TimedOut) return $"Timed out closing {matchLabel}";
		if (output.ExitCode != 0 && !force)
		{
			string err = output.Text.Trim();
			if (err.Length > 0) return $"Could not close {matchLabel}: {err}";
		}
		return force ? $"Force closed {matchLabel}" : $"Closed {matchLabel}";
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
