using System.Collections.Concurrent;
using System.Text.Json;
using CortanaKernel.Application;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Network;

public sealed class DesktopComputerEndpoint(IComputerPresence presence) : IComputerEndpoint
{
	private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(25);
	private static readonly TimeSpan ReminderLifetime = TimeSpan.FromSeconds(25);

	private readonly Lock _gate = new();
	private readonly Lock _viewGate = new();
	private volatile AgentConnection? _connection;
	private long _generation;
	private volatile DesktopLinkView _view = new(false, null, null, null, new Dictionary<string, double>(), null, []);

	public bool Connected => _connection is { Alive: true };

	public DesktopLinkView View
	{
		get
		{
			DesktopLinkView view = _view;
			return Connected && view.Connected ? view : view with { Connected = false, ConnectedSince = null, Capabilities = [] };
		}
	}

	internal Task Bind(JsonSocket socket, SourceHello hello, Action announce, CancellationToken token)
	{
		AgentConnection? previous;
		var connection = new AgentConnection(socket, hello.Capabilities ?? [], Dispatch, Dropped, token);

		lock (_gate)
		{
			announce();
			lock (_viewGate)
			{
				previous = _connection;
				_connection = connection;
				_generation++;
				var now = DateTimeOffset.UtcNow;
				_view = _view with
				{
					Connected = true,
					ConnectedSince = now,
					LastFactsAt = hello.Facts is { Count: > 0 } ? now : _view.LastFactsAt,
					Capabilities = connection.Capabilities
				};
			}
			presence.Changed(true);
		}

		previous?.Close();
		return connection.Start(65536);
	}

	public Task<Result<string>> Send(ComputerCommand command, string argument, CancellationToken token = default)
	{
		AgentConnection? connection;
		long generation;
		lock (_viewGate) (connection, generation) = (_connection, _generation);
		return Send(connection, generation, command, argument, token);
	}

	private async Task<Result<string>> Send(AgentConnection? connection, long generation, ComputerCommand command, string argument, CancellationToken token)
	{

		Result<string> Finish(DesktopCommandStatus status, string detail)
		{
			bool current;
			lock (_viewGate)
			{
				current = _generation == generation;
				if (current) _view = _view with { LastCommand = new(command.ToString(), status, detail, DateTimeOffset.UtcNow) };
			}
			if (current) presence.LinkChanged();

			return status is DesktopCommandStatus.Sent or DesktopCommandStatus.Completed
				? Result.Ok(detail)
				: Result.Fail<string>(detail);
		}

		if (token.IsCancellationRequested) return Finish(DesktopCommandStatus.Canceled, "The command was canceled");
		if (connection is not { Alive: true }) return Finish(DesktopCommandStatus.Disconnected, "The computer is not connected");

		if (command is ComputerCommand.PauseMedia or ComputerCommand.PlayMedia
			or ComputerCommand.NextTrack or ComputerCommand.PreviousTrack
			&& !connection.Capabilities.Contains(command.ToString(), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "This desktop agent does not advertise media controls");

		if (command is ComputerCommand.VolumeUp or ComputerCommand.VolumeDown
			or ComputerCommand.ToggleMute or ComputerCommand.ToggleMicMute
			&& !connection.Capabilities.Contains(command.ToString(), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "This desktop agent does not advertise audio controls");

		if (command == ComputerCommand.LockScreen
			&& !connection.Capabilities.Contains(nameof(ComputerCommand.LockScreen), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "This desktop agent does not advertise screen lock");

		if (command == ComputerCommand.KeepAwake
			&& !connection.Capabilities.Contains(nameof(ComputerCommand.KeepAwake), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "This desktop agent does not advertise Keep Awake");
		if (command == ComputerCommand.ListProcesses
			&& !connection.Capabilities.Contains(nameof(ComputerCommand.ListProcesses), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "Update the desktop agent to list processes");
		if (command == ComputerCommand.SetPollInterval
			&& !connection.Capabilities.Contains(nameof(ComputerCommand.SetPollInterval), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "Update the desktop agent to adjust polling");

		bool reminder = command == ComputerCommand.Remind;
		if (reminder && (string.IsNullOrWhiteSpace(argument) || argument.Length > 500))
			return Finish(DesktopCommandStatus.Failed, "Enter a reminder of up to 500 characters");

		bool actionAvailable = reminder && connection.Capabilities.Contains(nameof(ComputerCommand.Remind), StringComparer.OrdinalIgnoreCase);
		ComputerCommand sent = reminder && !actionAvailable ? ComputerCommand.Notify : command;
		DateTimeOffset? expiresAt = actionAvailable ? DateTimeOffset.UtcNow + ReminderLifetime : null;
		var id = Guid.NewGuid().ToString("N");
		var completion = new TaskCompletionSource<AgentReply?>(TaskCreationOptions.RunContinuationsAsynchronously);
		connection.Pending[id] = new PendingReply(completion, expiresAt);

		try
		{
			if (!connection.Write(new AgentCommand(id, sent.ToString(), argument, expiresAt)))
				return Finish(DesktopCommandStatus.Disconnected, "Could not reach the computer");

			// A power command can stop the agent before it can reply.
			if (sent is ComputerCommand.Shutdown or ComputerCommand.Suspend or ComputerCommand.Reboot
				or ComputerCommand.SwapOS or ComputerCommand.Notify)
				return Finish(DesktopCommandStatus.Sent, reminder
					? "Plain notification sent. The agent has no reminder action"
					: $"{command} sent to the computer");

			AgentReply? reply = await completion.Task.WaitAsync(actionAvailable ? ReminderLifetime + TimeSpan.FromSeconds(2) : ReplyTimeout, token);
			return reply is null
				? Finish(DesktopCommandStatus.Disconnected, "The computer disconnected before replying")
				: Finish(reply.Status ?? DesktopCommandStatus.Completed, reply.Text);
		}
		catch (TimeoutException)
		{
			return Finish(DesktopCommandStatus.TimedOut, "The computer did not reply in time");
		}
		catch (OperationCanceledException)
		{
			return Finish(DesktopCommandStatus.Canceled, "The command was canceled");
		}
		finally
		{
			connection.Pending.TryRemove(id, out _);
		}
	}

	private void Dispatch(AgentConnection connection, string frame)
	{
		using JsonDocument document = JsonDocument.Parse(frame);
		JsonElement root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String)
			throw new JsonException("Missing frame type");

		lock (_gate)
		{
			if (!ReferenceEquals(_connection, connection) || !connection.Alive) return;

			switch (type.GetString())
			{
				case Wire.Reply or Wire.ReminderResult
					when root.Deserialize<AgentReply>(CortanaEnvironment.WireJson) is { Id: not null, Text: not null } reply:
					if (!connection.Pending.TryGetValue(reply.Id, out PendingReply? pending)
						|| (reply.Type == Wire.ReminderResult) != pending.ExpiresAt.HasValue
						|| !connection.Pending.TryRemove(reply.Id, out _)) break;
					if (pending.ExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow)
						reply = reply with { Status = DesktopCommandStatus.Expired, Text = "The reminder expired" };
					pending.Completion.TrySetResult(reply);
					break;
				case Wire.Activity when root.Deserialize<AgentActivity>(CortanaEnvironment.WireJson)?.Activity is { } activity:
					presence.ActivityChanged(activity);
					break;
				case Wire.Reading when root.Deserialize<SourceReading>(CortanaEnvironment.WireJson)?.Values is { Count: > 0 } values:
					lock (_viewGate)
					{
						if (values.Any(value => value.Key is not ("at_desk" or "locked" or "gaming" or "fullscreen")))
							_view = _view with { LastReadingAt = DateTimeOffset.UtcNow, LastReadings = values };
					}
					presence.Observed(values);
					break;
				case Wire.Facts when root.Deserialize<SourceDescription>(CortanaEnvironment.WireJson)?.Values is { Count: > 0 } facts:
					lock (_viewGate) _view = _view with { LastFactsAt = DateTimeOffset.UtcNow };
					presence.Described(facts);
					presence.LinkChanged();
					break;
			}
		}
	}

	private void Dropped(AgentConnection connection)
	{
		lock (_gate)
		{
			lock (_viewGate)
			{
				if (!ReferenceEquals(_connection, connection)) return;
				_connection = null;
				_view = _view with { Connected = false, ConnectedSince = null, Capabilities = [] };
			}
			presence.Changed(false);
		}
	}

	private sealed record PendingReply(TaskCompletionSource<AgentReply?> Completion, DateTimeOffset? ExpiresAt);

	private sealed class AgentConnection(JsonSocket socket, IReadOnlyList<string> capabilities, Action<AgentConnection, string> dispatch,
		Action<AgentConnection> dropped, CancellationToken token) : SocketClient(socket, "Computer", token)
	{
		public IReadOnlyList<string> Capabilities { get; } = capabilities;

		public ConcurrentDictionary<string, PendingReply> Pending { get; } = new();
		public bool Write(AgentCommand command) => Send(JsonSerializer.Serialize(command, CortanaEnvironment.WireJson));

		protected override void OnFrame(string frame) => dispatch(this, frame);

		protected override void OnClosing()
		{
			foreach (PendingReply reply in Pending.Values) reply.Completion.TrySetResult(null);
		}

		protected override void OnClosed() => dropped(this);
	}
}
