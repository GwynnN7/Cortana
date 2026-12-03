using System.Collections.Concurrent;
using System.Text.Json;
using CortanaKernel.Application;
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
	public Result<string> Command(string source, string channel, PowerState state)
	{
		_connections.TryGetValue(source, out StationConnection? connection);

		if (connection is not { Alive: true }) return Result.Fail<string>($"{source} is not connected");

		string message = JsonSerializer.Serialize(
			new SourceCommand(Wire.Command, source, channel, state.ToString()), CortanaEnvironment.WireJson);

		return connection.Write(message)
			? Result.Ok($"{channel} {state.ToString().ToLowerInvariant()}")
			: Result.Fail<string>($"{source} did not accept the command");
	}

	internal Task Bind(JsonSocket socket, string source, Action announce, CancellationToken token)
	{
		StationConnection? previous;
		var connection = new StationConnection(socket, source, Dispatch, Dropped, token);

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

			Accept(connection.Source, frame);
		}
	}

	private void Accept(string source, string json)
	{
		using JsonDocument document = JsonDocument.Parse(json);
		JsonElement root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object
			|| !root.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String
			|| !root.TryGetProperty("values", out JsonElement values) || values.ValueKind != JsonValueKind.Object) return;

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

	private sealed class StationConnection(JsonSocket socket, string source, Action<StationConnection, string> accept,
		Action<StationConnection> dropped, CancellationToken token) : SocketClient(socket, "Station", token)
	{
		public string Source { get; } = source;

		public bool Write(string message) => Send(message);

		protected override void OnFrame(string frame) => accept(this, frame);

		protected override void OnClosed() => dropped(this);
	}
}
