using System.Net.Sockets;
using System.Text;

namespace CortanaLib.Runtime;

/// A single reader retains bytes across frames, including a partial UTF-8 character.
public sealed class JsonSocket(Socket socket)
{
	private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

	private readonly Lock _sendGate = new();
	private readonly byte[] _received = new byte[4096];
	private int _position;
	private int _length;

	public async Task<string?> Read(int limit, CancellationToken token = default, bool adjacentObjects = false)
	{
		using var frame = new MemoryStream();
		int depth = 0;
		bool quoted = false, escaped = false;

		while (true)
		{
			if (_position == _length)
			{
				_length = await socket.ReceiveAsync(_received, SocketFlags.None, token);
				_position = 0;
				if (_length == 0) return null;
			}

			byte b = _received[_position++];
			if (!adjacentObjects && b == '\n' && frame.Length > 0) break;
			if (frame.Length == 0 && (b is (byte)'\n' or (byte)'\r' or (byte)' ' or (byte)'\t'
				|| (adjacentObjects && b != '{'))) continue;
			if (frame.Length == limit) throw new InvalidDataException($"Frame exceeds {limit} bytes");
			frame.WriteByte(b);

			if (!adjacentObjects) continue;
			if (quoted)
			{
				if (escaped) escaped = false;
				else if (b == '\\') escaped = true;
				else if (b == '"') quoted = false;
			}
			else if (b == '"') quoted = true;
			else if (b == '{') depth++;
			else if (b == '}' && --depth == 0) break;
		}

		return Utf8.GetString(frame.GetBuffer(), 0, (int)frame.Length).Trim();
	}

	public void Send(string message)
	{
		byte[] bytes = Utf8.GetBytes(message + "\n");
		lock (_sendGate)
		{
			int sent = 0;
			while (sent < bytes.Length)
			{
				int count = socket.Send(bytes.AsSpan(sent));
				if (count == 0) throw new IOException("Socket closed during write");
				sent += count;
			}
		}
	}

	public void Close() => socket.Dispose();
}
