using System.ComponentModel;
using System.Diagnostics;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal sealed class MediaControl(
	Func<IReadOnlyList<string>, CancellationToken, Task<ProcessOutput>> run,
	bool supported,
	Func<string?>? reportedPlayer = null)
{
	private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);
	private readonly SemaphoreSlim _gate = new(1, 1);
	private string? _selected;

	public static MediaControl Local { get; } = new(RunPlayerctl, OperatingSystem.IsLinux(), () => Activity.ReportedPlayer);

	public static bool Handles(ComputerCommand command) =>
		command is ComputerCommand.PauseMedia or ComputerCommand.PlayMedia
			or ComputerCommand.NextTrack or ComputerCommand.PreviousTrack;

	public async Task<IReadOnlyList<string>> Capabilities()
	{
		if (!supported) return [];
		ProcessOutput? version = await ProbePlayerctl("--version", CancellationToken.None);
		return version is { ExitCode: 0, TimedOut: false }
			? [nameof(ComputerCommand.PauseMedia), nameof(ComputerCommand.PlayMedia),
				nameof(ComputerCommand.NextTrack), nameof(ComputerCommand.PreviousTrack)]
			: [];
	}

	public async Task<AgentReply> Execute(string id, ComputerCommand command)
	{
		AgentReply Reply(DesktopCommandStatus status, string message) => new(Wire.Reply, id, message, status);
		if (!supported) return Reply(DesktopCommandStatus.Unsupported, "Media controls require Linux");

		using var deadline = new CancellationTokenSource(CommandTimeout);
		try
		{
			await _gate.WaitAsync(deadline.Token);
			try
			{
				ProcessOutput listing = await run(["--list-all"], deadline.Token);
				if (listing.TimedOut) return Reply(DesktopCommandStatus.TimedOut, "Media control timed out");
				string[] players = listing.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				if (players.Length == 0)
					return Reply(DesktopCommandStatus.NoPlayer, "No media player is available");

				bool trackSkip = command is ComputerCommand.NextTrack or ComputerCommand.PreviousTrack;
				bool pause = command == ComputerCommand.PauseMedia;
				string operation = command switch
				{
					ComputerCommand.PauseMedia => "pause",
					ComputerCommand.PlayMedia => "play",
					ComputerCommand.NextTrack => "next",
					ComputerCommand.PreviousTrack => "previous",
					_ => "play"
				};
				string wanted = pause ? "Paused" : "Playing";

				var states = new List<(string Player, string State)>();
				foreach (string player in players)
				{
					ProcessOutput status = await run([$"--player={player}", "status"], deadline.Token);
					if (status.TimedOut) return Reply(DesktopCommandStatus.TimedOut, "Reading player state timed out");
					if (status.ExitCode == 0) states.Add((player, status.StandardOutput.Trim()));
				}

				if (states.Count == 0)
					return Reply(DesktopCommandStatus.NoPlayer, "No media player could report its status");
				string? reported = reportedPlayer?.Invoke();
				string playerName = states.FirstOrDefault(entry => entry.Player == reported).Player ?? (pause || trackSkip
					? states.FirstOrDefault(entry => entry.Player == _selected && entry.State == "Paused").Player
						?? states.FirstOrDefault(entry => entry.State == "Playing").Player ?? states[0].Player
					: states.FirstOrDefault(entry => entry.Player == _selected).Player
						?? states.FirstOrDefault(entry => entry.State == "Paused").Player ?? states[0].Player);

				string selector = $"--player={playerName}";
				ProcessOutput action = await run([selector, operation], deadline.Token);
				if (action.TimedOut) return Reply(DesktopCommandStatus.TimedOut, $"Media {operation} timed out");
				if (trackSkip)
				{
					if (action.ExitCode != 0)
						return Reply(DesktopCommandStatus.Failed, $"{playerName} could not skip ({operation})");
					return Reply(DesktopCommandStatus.Completed, command == ComputerCommand.NextTrack ? "Next track" : "Previous track");
				}

				ProcessOutput observed = await run([selector, "status"], deadline.Token);
				if (observed.TimedOut) return Reply(DesktopCommandStatus.TimedOut, "Reading player state timed out");
				string state = observed.StandardOutput.Trim();
				if (observed.ExitCode != 0) return Reply(DesktopCommandStatus.NoPlayer, $"{playerName} is unavailable");
				if (state != wanted)
					return Reply(DesktopCommandStatus.Failed, $"{playerName} is {state}; {operation} did not reach {wanted}");

				_selected = pause ? playerName : null;
				return Reply(DesktopCommandStatus.Completed, $"{playerName} is {state.ToLowerInvariant()}");
			}
			finally
			{
				_gate.Release();
			}
		}
		catch (OperationCanceledException) when (deadline.IsCancellationRequested)
		{
			return Reply(DesktopCommandStatus.TimedOut, "Media control timed out");
		}
		catch (Win32Exception)
		{
			return Reply(DesktopCommandStatus.Unsupported, "playerctl is unavailable");
		}
		catch (Exception ex)
		{
			return Reply(DesktopCommandStatus.Failed, $"Media control failed: {ex.Message}");
		}
	}

	private async Task<ProcessOutput?> ProbePlayerctl(string argument, CancellationToken token)
	{
		try { return await run([argument], token); }
		catch (Win32Exception) { return null; }
	}

	private static Task<ProcessOutput> RunPlayerctl(IReadOnlyList<string> arguments, CancellationToken token)
	{
		var start = new ProcessStartInfo("playerctl")
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		foreach (string argument in arguments) start.ArgumentList.Add(argument);
		return Shell.Capture(start, CommandTimeout, token);
	}
}
