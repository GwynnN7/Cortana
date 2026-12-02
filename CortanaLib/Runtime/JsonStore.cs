using System.Text.Json;
using CortanaLib.Primitives;

namespace CortanaLib.Runtime;

/// Atomic JSON files. A failed parse or replacement leaves the original available for repair.
public static class JsonStore
{
	private static readonly Lock Gate = new();

	public static Result<T?> ReadResult<T>(string path)
	{
		lock (Gate)
		{
			try
			{
				using FileStream file = File.OpenRead(path);
				T? value = JsonSerializer.Deserialize<T>(file, CortanaEnvironment.FileJson);
				return value is null
					? Result.Fail<T?>($"'{path}' contains a null JSON value")
					: Result.Ok<T?>(value);
			}
			catch (FileNotFoundException) { return Result.Ok<T?>(default); }
			catch (DirectoryNotFoundException) { return Result.Ok<T?>(default); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
			{
				return Result.Fail<T?>($"Could not read '{path}': {ex.Message}");
			}
		}
	}

	public static T? Read<T>(string path)
	{
		Result<T?> result = ReadResult<T>(path);
		if (result.IsOk) return result.Value;

		Log.Write("Storage", result.Error);
		return default;
	}

	public static T ReadOrNew<T>(string path) where T : new() => Read<T>(path) ?? new T();

	public static bool Write<T>(string path, T value) => Write(path, value, File.Move);

	internal static bool Write<T>(string path, T value, Action<string, string, bool> replace)
	{
		lock (Gate)
		{
			string temporary = path + $".{Guid.NewGuid():N}.tmp";
			try
			{
				Result<T?> original = ReadResult<T>(path);
				if (!original.IsOk)
				{
					Log.Error("Storage", original.Error);
					return false;
				}

				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
				var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew };
				if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
				using (var file = new FileStream(temporary, options))
				{
					JsonSerializer.Serialize(file, value, CortanaEnvironment.FileJson);
					file.Flush(flushToDisk: true);
				}

				replace(temporary, path, true);
				return true;
			}
			catch (Exception ex)
			{
				Log.Error("Storage", $"Could not write '{path}': {ex.Message}");
				return false;
			}
			finally
			{
				try { File.Delete(temporary); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Log.Error("Storage", $"Could not remove temporary file '{temporary}': {ex.Message}");
				}
			}
		}
	}
}
