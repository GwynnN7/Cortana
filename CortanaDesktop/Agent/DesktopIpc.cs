using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal sealed record DesktopIpcRequest(string Command, string Argument = "");

internal sealed record DesktopIpcResponse(bool Ok, string Message);

/// Local Unix domain socket IPC between the resident desktop agent and CLI invocations.
internal static class DesktopIpc
{
	private static readonly TimeSpan DefaultClientTimeout = TimeSpan.FromSeconds(25);
	private static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(25);

	public static string SocketPath
	{
		get
		{
			string root = OperatingSystem.IsWindows()
				? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
				: CortanaEnvironment.Read("XDG_RUNTIME_DIR") ?? "";
			if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
			return Path.Combine(root, "cortana", "desktop.sock");
		}
	}

	public static async Task Run(Func<DesktopIpcRequest, Task<DesktopIpcResponse>> handler, CancellationToken stopping = default)
	{
		string path = SocketPath;
		string? directory = Path.GetDirectoryName(path);
		if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
		TryDelete(path);

		using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
		try
		{
			listener.Bind(new UnixDomainSocketEndPoint(path));
			if (!OperatingSystem.IsWindows())
				File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
			listener.Listen(8);
			Log.Write("IPC", $"Listening on {path}");
		}
		catch (Exception ex)
		{
			Log.Write("IPC", $"Could not bind {path}: {ex.Message}");
			return;
		}

		try
		{
			while (!stopping.IsCancellationRequested)
			{
				Socket client = await listener.AcceptAsync(stopping);
				_ = Task.Run(() => Serve(client, handler, stopping), CancellationToken.None);
			}
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			Log.Write("IPC", $"Listener stopped: {ex.Message}");
		}
		finally
		{
			TryDelete(path);
		}
	}

	public static async Task<DesktopIpcResponse?> Send(string command, string argument = "", TimeSpan? timeout = null)
	{
		string path = SocketPath;
		if (!File.Exists(path)) return null;

		using var cts = new CancellationTokenSource(timeout ?? DefaultClientTimeout);
		using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
		try
		{
			await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token);
		}
		catch (SocketException)
		{
			return null;
		}

		await using var stream = new NetworkStream(socket, ownsSocket: false);
		using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };
		using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

		string payload = JsonSerializer.Serialize(new DesktopIpcRequest(command, argument), CortanaEnvironment.WireJson);
		await writer.WriteLineAsync(payload.AsMemory(), cts.Token);
		await writer.FlushAsync(cts.Token);

		string? line = await reader.ReadLineAsync(cts.Token);
		if (string.IsNullOrWhiteSpace(line))
			return new DesktopIpcResponse(false, "The desktop agent closed the connection without replying");

		return JsonSerializer.Deserialize<DesktopIpcResponse>(line, CortanaEnvironment.WireJson)
			?? new DesktopIpcResponse(false, "Received an invalid response from the desktop agent");
	}

	private static async Task Serve(Socket client, Func<DesktopIpcRequest, Task<DesktopIpcResponse>> handler, CancellationToken stopping)
	{
		using (client)
		try
		{
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
			cts.CancelAfter(HandlerTimeout);

			await using var stream = new NetworkStream(client, ownsSocket: false);
			using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
			using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };

			string? line = await reader.ReadLineAsync(cts.Token);
			if (string.IsNullOrWhiteSpace(line)) return;

			DesktopIpcRequest? request = JsonSerializer.Deserialize<DesktopIpcRequest>(line, CortanaEnvironment.WireJson);
			DesktopIpcResponse response = request is null
				? new DesktopIpcResponse(false, "Invalid IPC request")
				: await handler(request);

			string reply = JsonSerializer.Serialize(response, CortanaEnvironment.WireJson);
			await writer.WriteLineAsync(reply.AsMemory(), cts.Token);
			await writer.FlushAsync(cts.Token);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Log.Write("IPC", $"Request failed: {ex.Message}");
		}
	}

	private static void TryDelete(string path)
	{
		try
		{
			if (File.Exists(path)) File.Delete(path);
		}
		catch { }
	}
}
