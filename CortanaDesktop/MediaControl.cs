using System.ComponentModel;
using System.Diagnostics;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal sealed class MediaControl(
	Func<IReadOnlyList<string>, CancellationToken, Task<ProcessOutput>> run,
	bool supported,
	Func<string?>? reportedPlayer = null,
	Func<string, CancellationToken, Task<ProcessOutput>>? caelestia = null)
{
	private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);
	private const string NoActivePlayer = "No active player";
	private readonly SemaphoreSlim _gate = new(1, 1);
	private string? _selected;

	public static MediaControl Local { get; } = new(RunPlayerctl, OperatingSystem.IsLinux(), () => Activity.ReportedPlayer,
		(command, token) => Caelestia.Call($"mpris {command}", TimeSpan.FromSeconds(2), token));

	public static bool Handles(ComputerCommand command) => command is ComputerCommand.PauseMedia or ComputerCommand.PlayMedia;

	public async Task<IReadOnlyList<string>> Capabilities()
	{
		if (!supported) return [];
		ProcessOutput? version = await ProbePlayerctl("--version", CancellationToken.None);
		if (version is not { ExitCode: 0, TimedOut: false })
		{
			string? player = await ActiveProperty("dbusName", CancellationToken.None);
			if (player != NoActivePlayer && !IsPlayer(player)) return [];
		}

		return [nameof(ComputerCommand.PauseMedia), nameof(ComputerCommand.PlayMedia)];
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
				ProcessOutput? listing = await ProbePlayerctl("--list-all", deadline.Token);
				if (listing is { TimedOut: true }) return Reply(DesktopCommandStatus.TimedOut, "Media control timed out");
				string[] players = listing?.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
				bool pause = command == ComputerCommand.PauseMedia;
				if (players.Length == 0)
					return await ExecuteCaelestia(id, pause, deadline.Token) ?? (listing is null
						? Reply(DesktopCommandStatus.Unsupported, "Neither playerctl nor Caelestia media controls are available")
						: Reply(DesktopCommandStatus.NoPlayer, "No media player is available"));

				string operation = pause ? "pause" : "play";
				string wanted = pause ? "Paused" : "Playing";

				var states = new List<(string Player, string State)>();
				foreach (string player in players)
				{
					ProcessOutput status = await run([$"--player={player}", "status"], deadline.Token);
					if (status.TimedOut) return Reply(DesktopCommandStatus.TimedOut, "Reading player state timed out");
					if (status.ExitCode == 0) states.Add((player, status.StandardOutput.Trim()));
				}

				if (states.Count == 0)
					return await ExecuteCaelestia(id, pause, deadline.Token)
						?? Reply(DesktopCommandStatus.NoPlayer, "No media player could report its status");
				string? reported = reportedPlayer?.Invoke();
				string playerName = states.FirstOrDefault(entry => entry.Player == reported).Player ?? (pause
					? states.FirstOrDefault(entry => entry.Player == _selected && entry.State == "Paused").Player
						?? states.FirstOrDefault(entry => entry.State == "Playing").Player ?? states[0].Player
					: states.FirstOrDefault(entry => entry.Player == _selected).Player
						?? states.FirstOrDefault(entry => entry.State == "Paused").Player ?? states[0].Player);

				string selector = $"--player={playerName}";
				ProcessOutput action = await run([selector, operation], deadline.Token);
				if (action.TimedOut) return Reply(DesktopCommandStatus.TimedOut, $"Media {operation} timed out");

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

	private async Task<AgentReply?> ExecuteCaelestia(string id, bool pause, CancellationToken token)
	{
		if (caelestia is null) return null;
		AgentReply Reply(DesktopCommandStatus status, string message) => new(Wire.Reply, id, message, status);
		string? player = await ActiveProperty("dbusName", token);
		if (player == NoActivePlayer) return Reply(DesktopCommandStatus.NoPlayer, "Caelestia has no active media player");
		if (!IsPlayer(player)) return null;

		string wanted = pause ? "false" : "true";
		string outcome = pause ? "Media is paused" : "Media is playing";
		string? playing = await ActiveProperty("isPlaying", token);
		if (playing == wanted) return Reply(DesktopCommandStatus.Completed, outcome);
		if (playing is not ("true" or "false")) return null;

		string ability = pause ? "canPause" : "canPlay";
		if (await ActiveProperty(ability, token) != "true")
			return Reply(DesktopCommandStatus.Failed, $"Caelestia's active player cannot {(pause ? "pause" : "play")}");

		string action = pause ? "pause" : "play";
		ProcessOutput result = await caelestia(action, token);
		if (result.TimedOut) return Reply(DesktopCommandStatus.TimedOut, $"Caelestia media {action} timed out");
		if (result.ExitCode != 0) return Reply(DesktopCommandStatus.Failed, $"Caelestia could not {action} media");

		await Task.Delay(200, token);
		// Pausing can move the shell's active selection to another player.
		string? state = await ActiveProperty("isPlaying", token);
		return await ActiveProperty("dbusName", token) == player && state == wanted
			? Reply(DesktopCommandStatus.Completed, outcome)
			: Reply(DesktopCommandStatus.Sent, $"Caelestia sent {action} to the active media player");
	}

	private async Task<string?> ActiveProperty(string name, CancellationToken token)
	{
		if (caelestia is null) return null;
		ProcessOutput result = await caelestia($"getActive {name}", token);
		return result is { ExitCode: 0, TimedOut: false } ? result.StandardOutput.Trim() : null;
	}

	private static bool IsPlayer(string? name) => name?.StartsWith("org.mpris.MediaPlayer2.", StringComparison.Ordinal) == true;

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
