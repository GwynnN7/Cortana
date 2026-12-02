using System.Diagnostics;
using System.Text;

namespace CortanaLib.Runtime;

/// Runs shell commands with a timeout and a bounded, merged output. Shared by the Kernel and the desktop agent
public static class Shell
{
	private const int MaxOutput = 3500;

	public static string Path { get; } = Resolve();
	private static string Flag => Path.EndsWith("bash", StringComparison.Ordinal) ? "-lc" : "-c";

	private static string Resolve()
	{
		string? configured = CortanaEnvironment.Read("CORTANA_SHELL");
		if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

		foreach (string candidate in new[] { "/bin/bash", "/usr/bin/bash", "/bin/sh" })
			if (File.Exists(candidate)) return candidate;

		return "/bin/sh";
	}

	public static ProcessStartInfo StartInfo(string command, bool redirectStdout)
	{
		string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		string localBin = System.IO.Path.Combine(home, ".local", "bin");
		string current = CortanaEnvironment.Read("PATH", "");
		string path = current.Split(':').Contains(localBin) ? current : $"{localBin}:{current}";

		var info = new ProcessStartInfo
		{
			FileName = Path,
			Environment = { ["PATH"] = path },
			RedirectStandardInput = true,
			RedirectStandardOutput = redirectStdout,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		info.ArgumentList.Add(Flag);
		info.ArgumentList.Add(command);
		return info;
	}

	public static Process Start(string command)
	{
		var process = new Process { StartInfo = StartInfo(command, redirectStdout: false) };
		process.Start();
		return process;
	}

	public static void StartDetached(string command, TimeSpan delay)
	{
		_ = Task.Run(async () =>
		{
			await Task.Delay(delay);
			using Process process = Start(command);
			await process.WaitForExitAsync();
		});
	}

	public static async Task<string> Run(string command, TimeSpan timeout)
	{
		ProcessOutput result = await Capture(StartInfo(command, redirectStdout: true), timeout);
		string text = result.Text.TrimEnd();
		if (result.Truncated) text += "\n[output truncated]";
		if (result.TimedOut) text += $"\n[timed out after {timeout.TotalSeconds:0}s]";
		return text.Length == 0 ? "(no output)" : text.TrimStart('\n');
	}

	public static async Task<ProcessOutput> Capture(ProcessStartInfo start, TimeSpan timeout, CancellationToken token = default)
	{
		using var process = new Process { StartInfo = start };
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(timeout);

		var combined = new StringBuilder(MaxOutput);
		var stdout = new StringBuilder(MaxOutput);
		var gate = new Lock();
		bool truncated = false;
		bool timedOut = false;
		process.Start();
		if (start.RedirectStandardInput) process.StandardInput.Close();

		async Task Drain(StreamReader stream, bool isStdout)
		{
			var buffer = new char[1024];
			int count;
			while ((count = await stream.ReadAsync(buffer.AsMemory(), deadline.Token)) > 0)
			{
				lock (gate)
				{
					int keep = Math.Min(count, MaxOutput - combined.Length);
					combined.Append(buffer.AsSpan(0, keep));
					truncated |= keep < count;
					if (isStdout) stdout.Append(buffer.AsSpan(0, Math.Min(count, MaxOutput - stdout.Length)));
				}
			}
		}

		Task drained = Task.WhenAll(Drain(process.StandardOutput, true), Drain(process.StandardError, false));
		Task exited = process.WaitForExitAsync(deadline.Token);
		try
		{
			await Task.WhenAll(drained, exited).WaitAsync(deadline.Token);
		}
		catch (OperationCanceledException)
		{
			timedOut = true;
			try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
			await process.WaitForExitAsync();
			try { await drained; } catch (OperationCanceledException) { }
			token.ThrowIfCancellationRequested();
		}

		return new ProcessOutput(process.ExitCode, combined.ToString(), stdout.ToString(), truncated, timedOut);
	}
}

public sealed record ProcessOutput(int ExitCode, string Text, string StandardOutput, bool Truncated, bool TimedOut);
