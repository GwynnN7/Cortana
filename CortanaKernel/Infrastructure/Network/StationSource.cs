using System.Collections.Concurrent;
using System.Text.Json;
using CortanaKernel.Application;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Network;

/// Every announced sensor station, whatever hardware it runs on
public sealed class StationSource(SensorService sensors)
{
	private const int MaxBuffer = 8192;

	private readonly Lock _gate = new();
	private readonly ConcurrentDictionary<string, StationConnection> _connections = new(StringComparer.OrdinalIgnoreCase);

	/// Switching an output that lives on a station rather than on the Pi's header
	public ChannelWrite Command(string source, string channel, PowerState state, bool pulse = false, bool waitForConfirmation = true)
	{
		_connections.TryGetValue(source, out StationConnection? connection);

		if (connection is not { Alive: true }) return new(Result.Fail<string>($"{source} is not connected"));

		if (pulse && !connection.PulseOutputs.Contains(channel, StringComparer.OrdinalIgnoreCase))
			return new(Result.Fail<string>($"{source}/{channel} does not advertise pulse support"));

		string? requestId = pulse || connection.AcknowledgesOutputs ? Guid.NewGuid().ToString("N") : null;
		TaskCompletionSource<SourceOutputResult?>? completion = requestId is null
			? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
		if (requestId is not null) connection.Pending[requestId] = completion!;

		string message = JsonSerializer.Serialize(
			new SourceCommand(Wire.Command, source, channel, state.ToString(), requestId, pulse), CortanaEnvironment.WireJson);
		if (!connection.Write(message))
		{
			if (requestId is not null) connection.Pending.TryRemove(requestId, out _);
			return new(Result.Fail<string>($"{source} did not accept the command"));
		}

		Result<string> sent = Result.Ok(pulse ? "Pulse requested" : $"{channel} {state.ToString().ToLowerInvariant()} requested");
		if (completion is null || requestId is null) return new(sent);

		bool IsCurrent() => _connections.TryGetValue(source, out StationConnection? current)
			&& ReferenceEquals(current, connection) && current.Alive;

		Task<Result<string>> receipt = Confirm(connection, requestId, completion.Task, pulse, state);
		if (!waitForConfirmation) return new(sent, Receipt: receipt, IsCurrent: IsCurrent);
		Result<string> result = receipt.GetAwaiter().GetResult();
		if (result.IsOk && !IsCurrent()) return new(Result.Fail<string>($"{source} changed connection during the command"));
		return new(result, Confirmed: result.IsOk);
	}

	private static async Task<Result<string>> Confirm(StationConnection connection, string requestId,
		Task<SourceOutputResult?> response, bool pulse, PowerState state)
	{
		try
		{
			SourceOutputResult? reply = await response.WaitAsync(TimeSpan.FromSeconds(3));
			return reply is { Ok: true } ? Result.Ok(pulse ? "pulsed" : state.ToString())
				: Result.Fail<string>(reply?.Error ?? $"{connection.Source} disconnected or could not complete the output command");
		}
		catch (TimeoutException)
		{
			return Result.Fail<string>($"{connection.Source} did not confirm the output command");
		}
		finally { connection.Pending.TryRemove(requestId, out _); }
	}

	internal Task Bind(JsonSocket socket, string source, Action announce, CancellationToken token,
		IReadOnlyList<string>? pulseOutputs = null, bool acknowledgesOutputs = false)
	{
		StationConnection? previous;
		var connection = new StationConnection(socket, source, pulseOutputs ?? [], acknowledgesOutputs, Dispatch, Dropped, token);

		lock (_gate)
		{
			announce();
			_connections.TryGetValue(source, out previous);
			_connections[source] = connection;
			sensors.SetSourceOnline(source, true);
		}

		previous?.Close();
		return connection.Start(MaxBuffer, adjacentObjects: true);
	}

	private void Dispatch(StationConnection connection, string frame)
	{
		lock (_gate)
		{
			if (!_connections.TryGetValue(connection.Source, out StationConnection? current)
				|| !ReferenceEquals(current, connection) || !connection.Alive) return;

			Accept(connection, frame);
		}
	}

	private void Accept(StationConnection connection, string json)
	{
		string source = connection.Source;
		using JsonDocument document = JsonDocument.Parse(json);
		JsonElement root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object
			|| !root.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String) return;

		if (type.GetString() == Wire.OutputResult)
		{
			if (root.Deserialize<SourceOutputResult>(CortanaEnvironment.WireJson) is { RequestId.Length: > 0 } reply
				&& connection.Pending.TryRemove(reply.RequestId, out var pending))
				pending.TrySetResult(reply);
			return;
		}

		if (!root.TryGetProperty("values", out JsonElement values) || values.ValueKind != JsonValueKind.Object) return;
		switch (type.GetString())
		{
			case Wire.Facts:
				var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				foreach (JsonProperty entry in values.EnumerateObject()) facts[entry.Name] = entry.Value.ToString();
				if (facts.Count > 0) sensors.Describe(source, facts);
				break;
			case Wire.Reading:
				var readings = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
				foreach (JsonProperty entry in values.EnumerateObject())
					if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDouble(out double value) && double.IsFinite(value))
						readings[entry.Name] = value;
					else if (entry.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
						readings[entry.Name] = entry.Value.GetBoolean() ? 1 : 0;

				if (readings.Count > 0) sensors.Observe(source, readings, DateTimeOffset.Now);
				break;
		}
	}

	private void Dropped(StationConnection connection)
	{
		lock (_gate)
		{
			if (_connections.TryRemove(new KeyValuePair<string, StationConnection>(connection.Source, connection)))
				sensors.SetSourceOnline(connection.Source, false);
		}
	}

	private sealed class StationConnection(JsonSocket socket, string source, IReadOnlyList<string> pulseOutputs, bool acknowledgesOutputs,
		Action<StationConnection, string> accept,
		Action<StationConnection> dropped, CancellationToken token) : SocketClient(socket, "Station", token)
	{
		public string Source { get; } = source;
		public IReadOnlyList<string> PulseOutputs { get; } = pulseOutputs;
		public bool AcknowledgesOutputs { get; } = acknowledgesOutputs;
		public ConcurrentDictionary<string, TaskCompletionSource<SourceOutputResult?>> Pending { get; } = new();

		protected override void OnClosing()
		{
			foreach (var pending in Pending.Values) pending.TrySetResult(null);
		}

		public bool Write(string message) => Send(message);

		protected override void OnFrame(string frame) => accept(this, frame);

		protected override void OnClosed() => dropped(this);
	}
}
