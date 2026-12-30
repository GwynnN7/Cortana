using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal readonly record struct AudioSnapshot(int Volume, bool Muted, bool MicMuted);

internal sealed class AudioControl(
	Func<IReadOnlyList<string>, CancellationToken, Task<ProcessOutput>> run,
	bool supported)
{
	private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan WatchDebounce = TimeSpan.FromMilliseconds(250);
	private static readonly TimeSpan WatchRetry = TimeSpan.FromSeconds(15);
	private const int DefaultStepPercent = 5;
	private readonly SemaphoreSlim _gate = new(1, 1);
	private volatile bool _watching;

	public static AudioControl Local { get; } = new(RunWpctl, OperatingSystem.IsLinux());

	public bool Watching => _watching;

	public static bool Handles(ComputerCommand command) =>
		command is ComputerCommand.VolumeUp or ComputerCommand.VolumeDown
			or ComputerCommand.ToggleMute or ComputerCommand.ToggleMicMute;

	public async Task<IReadOnlyList<string>> Capabilities()
	{
		if (!supported) return [];
		ProcessOutput? probe = await Probe(["get-volume", "@DEFAULT_AUDIO_SINK@"], CancellationToken.None);
		return probe is { ExitCode: 0, TimedOut: false } && TryParseVolume(probe.StandardOutput, out _, out _)
			? [nameof(ComputerCommand.VolumeUp), nameof(ComputerCommand.VolumeDown),
				nameof(ComputerCommand.ToggleMute), nameof(ComputerCommand.ToggleMicMute)]
			: [];
	}

	public async Task<AudioSnapshot?> ReadSnapshot(CancellationToken token = default)
	{
		if (!supported) return null;
		ProcessOutput? sink = await Probe(["get-volume", "@DEFAULT_AUDIO_SINK@"], token);
		if (sink is not { ExitCode: 0, TimedOut: false } || !TryParseVolume(sink.StandardOutput, out int volume, out bool muted))
			return null;

		ProcessOutput? source = await Probe(["get-volume", "@DEFAULT_AUDIO_SOURCE@"], token);
		bool micMuted = source is { ExitCode: 0, TimedOut: false }
			&& TryParseVolume(source.StandardOutput, out _, out bool parsedMicMuted)
			&& parsedMicMuted;

		return new AudioSnapshot(volume, muted, micMuted);
	}

	/// Event-driven PipeWire/PulseAudio watcher via `pactl subscribe` so volume/mute polling is avoided at idle.
	public async Task Watch(Func<AudioSnapshot, Task> onChanged)
	{
		if (!supported) return;
		string? pactl = Caelestia.ResolveExecutable("pactl");
		if (pactl is null) return;

		var wake = new SemaphoreSlim(0, 1);
		_ = Task.Run(async () =>
		{
			while (true)
			{
				await wake.WaitAsync();
				await Task.Delay(WatchDebounce);
				while (wake.CurrentCount > 0) await wake.WaitAsync();
				try
				{
					if (await ReadSnapshot() is { } snapshot)
						await onChanged(snapshot);
				}
				catch (Exception ex)
				{
					Log.Write("Audio", $"Could not refresh audio state: {ex.Message}");
				}
			}
		});

		while (true)
		{
			try
			{
				var start = new ProcessStartInfo(pactl)
				{
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				start.ArgumentList.Add("subscribe");

				using Process? process = Process.Start(start);
				if (process is null) return;
				_ = process.StandardError.ReadToEndAsync();

				// Wait briefly before assuming the stream connected so immediate failures do not suppress fallback polling.
				Task<string?> firstRead = process.StandardOutput.ReadLineAsync();
				Task exited = process.WaitForExitAsync();
				Task ready = await Task.WhenAny(firstRead, exited, Task.Delay(TimeSpan.FromSeconds(1)));

				if (ready == exited)
				{
					_watching = false;
					await Task.Delay(WatchRetry);
					continue;
				}

				_watching = true;
				string? line = ready == firstRead ? await firstRead : await firstRead;
				while (line is not null)
				{
					if (IsRelevantAudioEvent(line) && wake.CurrentCount == 0)
					{
						try { wake.Release(); } catch (SemaphoreFullException) { }
					}
					line = await process.StandardOutput.ReadLineAsync();
				}

				await process.WaitForExitAsync();
			}
			catch (Win32Exception)
			{
				_watching = false;
				return;
			}
			catch (Exception ex)
			{
				Log.Write("Audio", $"Audio watch stopped: {ex.Message}");
			}
			finally
			{
				_watching = false;
			}

			await Task.Delay(WatchRetry);
		}
	}

	internal static bool IsRelevantAudioEvent(string line) =>
		line.Contains(" on sink #", StringComparison.Ordinal)
		|| line.Contains(" on source #", StringComparison.Ordinal)
		|| line.Contains(" on server #", StringComparison.Ordinal);

	public async Task<AgentReply> Execute(string id, ComputerCommand command, string argument = "")
	{
		AgentReply Reply(DesktopCommandStatus status, string message) => new(Wire.Reply, id, message, status);
		if (!supported) return Reply(DesktopCommandStatus.Unsupported, "Audio controls require Linux with PipeWire");

		using var deadline = new CancellationTokenSource(CommandTimeout);
		try
		{
			await _gate.WaitAsync(deadline.Token);
			try
			{
				int step = ParseStep(argument);
				IReadOnlyList<string> args = command switch
				{
					ComputerCommand.VolumeUp => ["set-volume", "-l", "1.0", "@DEFAULT_AUDIO_SINK@", $"{step}%+"],
					ComputerCommand.VolumeDown => ["set-volume", "@DEFAULT_AUDIO_SINK@", $"{step}%-"],
					ComputerCommand.ToggleMute => ["set-mute", "@DEFAULT_AUDIO_SINK@", "toggle"],
					ComputerCommand.ToggleMicMute => ["set-mute", "@DEFAULT_AUDIO_SOURCE@", "toggle"],
					_ => []
				};
				if (args.Count == 0) return Reply(DesktopCommandStatus.Unsupported, $"Unsupported audio command '{command}'");

				ProcessOutput action = await run(args, deadline.Token);
				if (action.TimedOut) return Reply(DesktopCommandStatus.TimedOut, "Audio control timed out");
				if (action.ExitCode != 0) return Reply(DesktopCommandStatus.Failed, $"Audio control failed ({action.Text})");

				AudioSnapshot? snapshot = await ReadSnapshot(deadline.Token);
				string summary = command switch
				{
					ComputerCommand.ToggleMicMute => snapshot is { } s ? (s.MicMuted ? "Microphone muted" : "Microphone live") : "Microphone toggled",
					ComputerCommand.ToggleMute => snapshot is { } s ? (s.Muted ? "Audio muted" : $"Audio unmuted ({s.Volume}%)") : "Audio mute toggled",
					_ => snapshot is { } s ? $"Volume {s.Volume}%{(s.Muted ? " (muted)" : "")}" : "Volume updated"
				};
				return Reply(DesktopCommandStatus.Completed, summary);
			}
			finally
			{
				_gate.Release();
			}
		}
		catch (OperationCanceledException) when (deadline.IsCancellationRequested)
		{
			return Reply(DesktopCommandStatus.TimedOut, "Audio control timed out");
		}
		catch (Win32Exception)
		{
			return Reply(DesktopCommandStatus.Unsupported, "wpctl is unavailable");
		}
		catch (Exception ex)
		{
			return Reply(DesktopCommandStatus.Failed, $"Audio control failed: {ex.Message}");
		}
	}

	internal static bool TryParseVolume(string output, out int percent, out bool muted)
	{
		percent = 0;
		muted = false;
		if (string.IsNullOrWhiteSpace(output)) return false;

		string trimmed = output.Trim();
		muted = trimmed.Contains("[MUTED]", StringComparison.OrdinalIgnoreCase);

		int colon = trimmed.IndexOf(':');
		string rest = colon >= 0 ? trimmed[(colon + 1)..].Trim() : trimmed;
		string token = rest.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
		if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double scalar)) return false;

		percent = Math.Clamp((int)Math.Round(scalar * 100), 0, 150);
		return true;
	}

	private static int ParseStep(string argument)
	{
		string cleaned = argument.Trim().TrimEnd('%');
		return int.TryParse(cleaned, NumberStyles.None, CultureInfo.InvariantCulture, out int step)
			? Math.Clamp(step, 1, 25)
			: DefaultStepPercent;
	}

	private async Task<ProcessOutput?> Probe(IReadOnlyList<string> args, CancellationToken token)
	{
		try { return await run(args, token); }
		catch (Win32Exception) { return null; }
		catch (OperationCanceledException) { return null; }
	}

	private static Task<ProcessOutput> RunWpctl(IReadOnlyList<string> arguments, CancellationToken token)
	{
		var start = new ProcessStartInfo("wpctl")
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		foreach (string argument in arguments) start.ArgumentList.Add(argument);
		return Shell.Capture(start, CommandTimeout, token);
	}
}
