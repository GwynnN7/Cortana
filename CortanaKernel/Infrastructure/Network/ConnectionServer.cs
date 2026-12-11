using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Network;

public sealed class ConnectionServer(DesktopComputerEndpoint desktop, StationSource station, Fabric fabric)
{
	private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
	private const int MaxHello = 8192;

	internal Task Listen(CancellationToken stoppingToken)
	{
		string? configured = CortanaEnvironment.Read("CORTANA_TCP_PORT");
		if (string.IsNullOrWhiteSpace(configured)) return Task.CompletedTask;
		int port = int.Parse(configured);

		var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
		try
		{
			server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
			server.Bind(new IPEndPoint(IPAddress.Any, port));
			server.Listen(8);
		}
		catch
		{
			server.Dispose();
			throw;
		}

		Log.Write("Network", $"Listening for the desktop and the station on port {port}");
		return Accept(server, stoppingToken);
	}

	private async Task Accept(Socket server, CancellationToken stoppingToken)
	{
		var sessions = new HashSet<Task>();
		try
		{
			while (!stoppingToken.IsCancellationRequested)
			{
				Socket socket = await server.AcceptAsync(stoppingToken);
				sessions.RemoveWhere(task => task.IsCompleted);
				sessions.Add(Handshake(socket, stoppingToken, waitForPeer: true));
			}
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
		finally
		{
			server.Dispose();
			await Task.WhenAll(sessions);
		}
	}

	internal async Task Handshake(Socket socket, CancellationToken token, bool waitForPeer = false)
	{
		var peer = new JsonSocket(socket);
		var bound = false;

		try
		{
			socket.SendTimeout = 2000;
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
			cts.CancelAfter(HandshakeTimeout);

			string? frame = await peer.Read(MaxHello, cts.Token, adjacentObjects: true);
			if (frame is null) return;

			var hello = JsonSerializer.Deserialize<SourceHello>(frame, CortanaEnvironment.WireJson);
			if (hello is not { Type: Wire.Hello, Magic: Wire.Magic, Version: > 0, Outputs: not null, Inputs: not null }
				|| string.IsNullOrWhiteSpace(hello.Source)
				|| !Enum.IsDefined(hello.Kind)
				|| hello.Source.Equals(SourceIds.Raspberry, StringComparison.OrdinalIgnoreCase)
				|| hello.Source.Equals(SourceIds.Kernel, StringComparison.OrdinalIgnoreCase)
				|| (hello.Kind == SourceKind.Computer) != hello.Source.Equals(SourceIds.Computer, StringComparison.OrdinalIgnoreCase))
			{
				peer.Send("FIN");
				return;
			}

			peer.Send(JsonSerializer.Serialize(new SourceWelcome(Wire.Welcome, true, "announced", TypedFacts: true), CortanaEnvironment.WireJson));
			bool isStation = hello.Kind == SourceKind.Station;
			string[] pulseOutputs = isStation
				? [.. hello.Outputs.Intersect(hello.PulseOutputs ?? [], StringComparer.OrdinalIgnoreCase)] : [];
			string[] pulseOnlyOutputs = [.. pulseOutputs.Intersect(hello.PulseOnlyOutputs ?? [], StringComparer.OrdinalIgnoreCase)];
			bool acknowledgesOutputs = isStation
				&& hello.Capabilities?.Contains(Wire.OutputAcknowledgements, StringComparer.OrdinalIgnoreCase) == true;
			void Announce()
			{
				fabric.Announce(new SourceDescriptor(hello.Source, hello.Kind,
					hello.Kind == SourceKind.Computer ? [] : hello.Outputs, hello.Inputs, pulseOutputs, pulseOnlyOutputs));
				fabric.Describe(hello.Source, hello.Facts);
			}

			Log.Write("Network", $"{hello.Source} announced {hello.Outputs.Count} output(s) and {hello.Inputs.Count} input(s)");
			token.ThrowIfCancellationRequested();
			Task session = hello.Kind == SourceKind.Computer
				? desktop.Bind(peer, hello, Announce, token)
				: station.Bind(peer, hello.Source, Announce, token, pulseOutputs, acknowledgesOutputs);

			bound = true;
			if (waitForPeer) await session;
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { }
		catch (Exception ex)
		{
			Log.Write("Network", $"Handshake failed: {ex.Message}");
		}
		finally
		{
			if (!bound) peer.Close();
		}
	}
}

/// One long-lived connection. Reading starts after the owner has installed it as current.
public abstract class SocketClient(JsonSocket socket, string name, CancellationToken stoppingToken)
{
	private static readonly TimeSpan DropAfter = TimeSpan.FromSeconds(30);
	private int _closed;
	private int _parseFailures;
	private string? _lastFailure;

	public bool Alive => Volatile.Read(ref _closed) == 0;

	protected abstract void OnFrame(string frame);
	protected virtual void OnClosing() { }
	protected abstract void OnClosed();

	public Task Start(int maxFrame, bool adjacentObjects = false) => ReadLoop(maxFrame, adjacentObjects);

	protected bool Send(string message)
	{
		if (!Alive) return false;
		try
		{
			socket.Send(message);
			return true;
		}
		catch (Exception ex)
		{
			Log.Write(name, $"Write failed: {ex.Message}");
			Close();
			return false;
		}
	}

	public void Close()
	{
		if (Interlocked.Exchange(ref _closed, 1) != 0) return;
		socket.Close();
		OnClosing();
	}

	private async Task ReadLoop(int maxFrame, bool adjacentObjects)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
		try
		{
			while (Alive)
			{
				deadline.CancelAfter(DropAfter);
				string? frame = await socket.Read(maxFrame, deadline.Token, adjacentObjects);
				deadline.CancelAfter(Timeout.InfiniteTimeSpan);
				if (frame is null || !Alive) break;

				try
				{
					OnFrame(frame);
				}
				catch (JsonException ex)
				{
					_lastFailure = ex.Message;
					_parseFailures++;
					if (_parseFailures == 100) ReportParseFailures();
				}
			}
		}
		catch (Exception ex) when (ex is not OperationCanceledException && Alive)
		{
			Log.Write(name, $"The read loop ended: {ex.Message}");
		}
		catch (Exception) when (!Alive || deadline.IsCancellationRequested) { }
		finally
		{
			ReportParseFailures();
			Close();
			OnClosed();
		}
	}

	private void ReportParseFailures()
	{
		if (_parseFailures == 0) return;
		Log.Write(name, $"Ignored {_parseFailures} malformed frame(s). Last failure: {_lastFailure}");
		_parseFailures = 0;
	}
}
