using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CortanaKernel.Application;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Infrastructure.Raspberry;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Network;

public sealed class DesktopComputerEndpoint : IComputerEndpoint
{
	private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(25);
	private static readonly TimeSpan ReminderLifetime = TimeSpan.FromSeconds(25);
	private static readonly TimeSpan ShutdownDisconnectTimeout = TimeSpan.FromMinutes(3);

	private readonly IComputerPresence _presence;
	private readonly Func<Result<string>> _wake;
	private readonly Lock _gate = new();
	private readonly Lock _viewGate = new();
	private volatile AgentConnection? _connection;
	private long _generation;
	private TaskCompletionSource _nextConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private volatile DesktopLinkView _view = new(false, null, null, null, new Dictionary<string, double>(), null, []);

	public DesktopComputerEndpoint(IComputerPresence presence, RaspberryHost host)
		: this(presence, () => host.WakeComputer(host.Profile.DesktopMac)) { }

	internal DesktopComputerEndpoint(IComputerPresence presence, Func<Result<string>> wake)
	{
		_presence = presence;
		_wake = wake;
	}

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
				_nextConnection.TrySetResult();
				_nextConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
				var now = DateTimeOffset.UtcNow;
				_view = _view with
				{
					Connected = true,
					ConnectedSince = now,
					LastFactsAt = hello.Facts is { Count: > 0 } ? now : _view.LastFactsAt,
					Capabilities = connection.Capabilities
				};
			}
			_presence.Changed(true);
		}

		previous?.Close();
		return connection.Start(65536);
	}

	public Result<string> WakeOnLan() => _wake();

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
			if (current) _presence.LinkChanged();

			return status is DesktopCommandStatus.Sent or DesktopCommandStatus.Completed
				? Result.Ok(detail)
				: Result.Fail<string>(detail);
		}

		if (token.IsCancellationRequested) return Finish(DesktopCommandStatus.Canceled, "The command was canceled");
		if (connection is not { Alive: true }) return Finish(DesktopCommandStatus.Disconnected, "The computer is not connected");

		if (command is ComputerCommand.PauseMedia or ComputerCommand.PlayMedia
			&& !connection.Capabilities.Contains(command.ToString(), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "This desktop agent does not advertise media controls");

		if (command == ComputerCommand.KeepAwake
			&& !connection.Capabilities.Contains(nameof(ComputerCommand.KeepAwake), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "This desktop agent does not advertise Caelestia Keep Awake");
		if (command == ComputerCommand.ListProcesses
			&& !connection.Capabilities.Contains(nameof(ComputerCommand.ListProcesses), StringComparer.OrdinalIgnoreCase))
			return Finish(DesktopCommandStatus.Unsupported, "Update the desktop agent to list processes");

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
				or ComputerCommand.BootIntoOtherOperatingSystem or ComputerCommand.Notify)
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

	public async Task<long> ShutDownAndWaitForDisconnect(TimeSpan grace, CancellationToken token = default)
	{
		AgentConnection? connection;
		long generation;
		Task reconnected;
		lock (_viewGate) (connection, generation, reconnected) = (_connection, _generation, _nextConnection.Task);

		if (connection is not { Alive: true })
			throw new InvalidOperationException("The desktop agent is disconnected. Its supply has been left on");

		Result<string> sent = await Send(connection, generation, ComputerCommand.Shutdown, "", token);
		token.ThrowIfCancellationRequested();
		if (!sent.IsOk) throw new InvalidOperationException(sent.Error);

		try
		{
			await connection.Disconnected.Task.WaitAsync(ShutdownDisconnectTimeout, token);
		}
		catch (TimeoutException)
		{
			throw new TimeoutException("The desktop did not disconnect after shutdown. Its supply has been left on");
		}

		using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
		long started = Stopwatch.GetTimestamp();
		TimeSpan remaining = grace;
		while (remaining > TimeSpan.Zero)
		{
			TimeSpan delayFor = remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining;
			Task delay = Task.Delay(delayFor, timer.Token);
			if (await Task.WhenAny(reconnected, delay) == reconnected)
			{
				timer.Cancel();
				token.ThrowIfCancellationRequested();
				throw new InvalidOperationException("The desktop reconnected. Its supply has been left on");
			}
			await delay;
			remaining = grace - Stopwatch.GetElapsedTime(started);
		}

		token.ThrowIfCancellationRequested();
		return generation;
	}

	public bool TryCutAfterDisconnect(long generation, Action cut)
	{
		lock (_viewGate)
		{
			if (_generation != generation || _connection is not null) return false;
			cut();
			return true;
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
					_presence.ActivityChanged(activity);
					break;
				case Wire.Reading when root.Deserialize<SourceReading>(CortanaEnvironment.WireJson)?.Values is { Count: > 0 } values:
					lock (_viewGate)
					{
						if (values.Any(value => value.Key is not ("at_desk" or "locked")))
							_view = _view with { LastReadingAt = DateTimeOffset.UtcNow, LastReadings = values };
					}
					_presence.Observed(values);
					break;
				case Wire.Facts when root.Deserialize<SourceDescription>(CortanaEnvironment.WireJson)?.Values is { Count: > 0 } facts:
					lock (_viewGate) _view = _view with { LastFactsAt = DateTimeOffset.UtcNow };
					_presence.Described(facts);
					_presence.LinkChanged();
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
			_presence.Changed(false);
		}
	}

	private sealed record PendingReply(TaskCompletionSource<AgentReply?> Completion, DateTimeOffset? ExpiresAt);

	private sealed class AgentConnection(JsonSocket socket, IReadOnlyList<string> capabilities, Action<AgentConnection, string> dispatch,
		Action<AgentConnection> dropped, CancellationToken token) : SocketClient(socket, "Computer", token)
	{
		public IReadOnlyList<string> Capabilities { get; } = capabilities;

		public ConcurrentDictionary<string, PendingReply> Pending { get; } = new();
		public TaskCompletionSource Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public bool Write(AgentCommand command) => Send(JsonSerializer.Serialize(command, CortanaEnvironment.WireJson));

		protected override void OnFrame(string frame) => dispatch(this, frame);

		protected override void OnClosing()
		{
			foreach (PendingReply reply in Pending.Values) reply.Completion.TrySetResult(null);
		}

		protected override void OnClosed()
		{
			dropped(this);
			Disconnected.TrySetResult();
		}
	}
}
