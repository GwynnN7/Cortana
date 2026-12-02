using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaDesktop;

internal static class Activity
{
	private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(750);
	private static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

	private static readonly Dictionary<string, ActivityCategory> Map = new(StringComparer.OrdinalIgnoreCase)
	{
		["code"] = ActivityCategory.Coding,
		["com.microsoft.vscode"] = ActivityCategory.Coding,
		["foot"] = ActivityCategory.Coding,
		["kitty"] = ActivityCategory.Coding,
		["alacritty"] = ActivityCategory.Coding,
		["com.anthropic.claude"] = ActivityCategory.Coding,
		["lm-studio"] = ActivityCategory.Coding,
		["md.obsidian.obsidian"] = ActivityCategory.Studying,
		["org.pwmt.zathura"] = ActivityCategory.Studying,
		["zathura"] = ActivityCategory.Studying,
		["evince"] = ActivityCategory.Studying,
		["org.gnome.evince"] = ActivityCategory.Studying,
		["okular"] = ActivityCategory.Studying,
		["sioyek"] = ActivityCategory.Studying,
		["com.github.johnfactotum.foliate"] = ActivityCategory.Studying,
		["jetbrains-rider"] = ActivityCategory.Coding,
		["zen"] = ActivityCategory.Browsing,
		["firefox"] = ActivityCategory.Browsing,
		["chromium"] = ActivityCategory.Browsing,
		["org.telegram.desktop"] = ActivityCategory.Browsing,
		["equibop"] = ActivityCategory.Browsing,
		["vesktop"] = ActivityCategory.Browsing,
		["tidal-hifi"] = ActivityCategory.Media,
		["spotify"] = ActivityCategory.Media,
		["sone"] = ActivityCategory.Media,
		["io.github.lullabyx.sone"] = ActivityCategory.Media,
		["mpv"] = ActivityCategory.Media,
		["celluloid"] = ActivityCategory.Media,
		["io.github.celluloid_player.celluloid"] = ActivityCategory.Media,
		["vlc"] = ActivityCategory.Media,
		["gamescope"] = ActivityCategory.Gaming,
		["steam_app"] = ActivityCategory.Gaming,
		["lutris"] = ActivityCategory.Gaming,
		["net.lutris.lutris"] = ActivityCategory.Gaming,
		["faugus-launcher"] = ActivityCategory.Gaming,
		["io.github.faugus.faugus-launcher"] = ActivityCategory.Gaming,
		["heroic"] = ActivityCategory.Gaming
	};

	private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
	{
		["code"] = "VS Code",
		["com.microsoft.vscode"] = "VS Code",
		["foot"] = "Terminal",
		["kitty"] = "Terminal",
		["alacritty"] = "Terminal",
		["com.anthropic.claude"] = "Claude",
		["lm-studio"] = "LM Studio",
		["md.obsidian.obsidian"] = "Obsidian",
		["jetbrains-rider"] = "Rider",
		["zen"] = "Zen",
		["firefox"] = "Firefox",
		["chromium"] = "Chromium",
		["org.telegram.desktop"] = "Telegram",
		["equibop"] = "Discord",
		["vesktop"] = "Discord",
		["tidal-hifi"] = "TIDAL",
		["spotify"] = "Spotify",
		["sone"] = "SONE",
		["io.github.lullabyx.sone"] = "SONE",
		["mpv"] = "mpv",
		["celluloid"] = "Celluloid",
		["io.github.celluloid_player.celluloid"] = "Celluloid",
		["vlc"] = "VLC",
		["lutris"] = "Lutris",
		["net.lutris.lutris"] = "Lutris",
		["faugus-launcher"] = "Faugus",
		["io.github.faugus.faugus-launcher"] = "Faugus",
		["org.pwmt.zathura"] = "Zathura",
		["zathura"] = "Zathura",
		["evince"] = "Evince",
		["org.gnome.evince"] = "Evince",
		["okular"] = "Okular",
		["sioyek"] = "Sioyek",
		["heroic"] = "Heroic",
		["gamescope"] = "Game",
		["steam_app"] = "Game"
	};

	private static readonly Lock Gate = new();
	private static readonly SemaphoreSlim Wake = new(0, 1);

	private const int Unknown = -1;

	private static readonly string[] IdleDaemons = ["hypridle", "swayidle"];

	private static readonly TimeSpan LockPoll = TimeSpan.FromSeconds(10);

	/// How far behind the lock poll has to fall before the only explanation is that the machine slept
	private static readonly TimeSpan Slept = TimeSpan.FromSeconds(60);

	private static ActivityDetail _detail = ActivityDetail.NowPlaying;
	private static bool _locked;
	private static int _idleSeconds;

	/// Anything hypridle wrote before this belongs to the session that was suspended, not to this one.
	/// Only the lock loop touches it, and it is the only caller of IdleSeconds, so it needs no gate
	private static DateTime _idleTrustedFrom = DateTime.MinValue;
	private static NowPlaying? _playing;
	private static string? _playerInstance;
	internal static string? ReportedPlayer { get { lock (Gate) return _playerInstance; } }
	private static DesktopActivity? _reported;
	private static DateTimeOffset _since = DateTimeOffset.Now;
	private static DateTimeOffset _sent = DateTimeOffset.MinValue;

	public static void Start(Action<DesktopActivity> publish)
	{
		LoadOverrides();
		_ = Task.Run(() => WatchLoop(publish));
		_ = Task.Run(() => DebounceLoop(publish));
		_ = Task.Run(MusicLoop);
		_ = Task.Run(LockLoop);
	}

	public static void Resend(Action<DesktopActivity> publish)
	{
		DesktopActivity? current;
		lock (Gate) current = _reported;
		if (current != null) publish(current);
	}

	public static ActivityDetail Detail
	{
		get { lock (Gate) return _detail; }
	}

	/// The privacy dial belongs to this machine, so it is written here rather than kept in the Kernel
	public static string SetDetail(string wanted)
	{
		if (!Enum.TryParse(wanted, true, out ActivityDetail level))
			return $"Use one of: {string.Join(", ", Enum.GetNames<ActivityDetail>())}";

		lock (Gate) _detail = level;

		string path = CortanaEnvironment.Path_(CortanaFolder.Config, "activity.conf");

		try
		{
			string[] lines = File.Exists(path) ? File.ReadAllLines(path) : [];
			string[] kept = [.. lines.Where(line => !line.Split('#')[0].TrimStart().StartsWith("detail", StringComparison.OrdinalIgnoreCase))];

			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllLines(path, [.. kept, $"detail = {level}"]);
		}
		catch (Exception ex)
		{
			return $"Set to {level} for now, but saving failed: {ex.Message}";
		}

		return $"Reporting {Explain(level)}";
	}

	public static string Explain(ActivityDetail level) => level switch
	{
		ActivityDetail.CategoryOnly => "the category only, no window titles or music",
		ActivityDetail.GameTitles => "the category and game titles, but not music",
		_ => "the category, game titles and what is playing"
	};

	private static void LoadOverrides()
	{
		string path = CortanaEnvironment.Path_(CortanaFolder.Config, "activity.conf");
		if (!File.Exists(path)) return;

		foreach (string line in File.ReadAllLines(path))
		{
			string entry = line.Split('#')[0].Trim();
			string[] parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
			if (parts.Length != 2) continue;

			if (parts[0].Equals("detail", StringComparison.OrdinalIgnoreCase))
			{
				if (Enum.TryParse(parts[1], true, out ActivityDetail level)) _detail = level;
			}
			else if (Enum.TryParse(parts[1], true, out ActivityCategory category))
			{
				Map[parts[0]] = category;
			}
		}
	}

	private static async Task WatchLoop(Action<DesktopActivity> publish)
	{
		while (true)
		{
			try
			{
				if (!await Listen()) await Poll(publish);
			}
			catch (Exception ex)
			{
				Log.Write("Activity", $"Watch stopped: {ex.Message}");
			}

			await Task.Delay(PollInterval);
		}
	}

	private static async Task<bool> Listen()
	{
		string? signature = CortanaEnvironment.Read("HYPRLAND_INSTANCE_SIGNATURE");
		string? runtime = CortanaEnvironment.Read("XDG_RUNTIME_DIR");
		if (signature is not { Length: > 0 } || runtime is not { Length: > 0 }) return false;


		string path = Path.Combine(runtime, "hypr", signature, ".socket2.sock");
		if (!File.Exists(path)) return false;

		using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
		await socket.ConnectAsync(new UnixDomainSocketEndPoint(path));

		byte[] buffer = new byte[4096];
		Nudge();

		while (true)
		{
			int read = await socket.ReceiveAsync(buffer);
			if (read <= 0) return true;

			string chunk = Encoding.UTF8.GetString(buffer, 0, read);
			foreach (string line in chunk.Split('\n', StringSplitOptions.RemoveEmptyEntries))
			{
				string name = line.Split(">>")[0];
				if (name is "activewindow" or "activewindowv2" or "fullscreen" or "closewindow" or "workspace" or "focusedmon")
					Nudge();
			}
		}
	}

	private static async Task Poll(Action<DesktopActivity> publish)
	{
		for (var i = 0; i < 12; i++)
		{
			Evaluate(publish);
			await Task.Delay(PollInterval);
		}
	}

	private static async Task LockLoop()
	{
		DateTime polled = DateTime.Now;

		while (true)
		{
			try
			{
				DateTime now = DateTime.Now;

				// This loop cannot fall this far behind while the machine is awake, so it was suspended.
				// Waking it from somewhere else is not somebody sitting down, and what hypridle last
				// said described the session that was interrupted
				if (now - polled > LockPoll + Slept) _idleTrustedFrom = now;
				polled = now;

				bool locked = ScreenLocked();
				int idle = IdleSeconds();

				bool changed;
				lock (Gate)
				{
					changed = locked != _locked || Math.Sign(idle) != Math.Sign(_idleSeconds);
					_locked = locked;
					_idleSeconds = idle;
				}

				if (changed) Nudge();
			}
			catch (Exception ex)
			{
				Log.Write("Activity", $"Could not read the lock state: {ex.Message}");
			}

			await Task.Delay(LockPoll);
		}
	}

	/// Zero says somebody is definitely using the machine, a positive number how long they have not
	/// been, and Unknown that nothing trustworthy has been said. Only hypridle can reach the first of
	/// those: a marker that is missing, unreadable or older than the last resume is silence, and
	/// silence is never a person. A fresh boot wipes the runtime directory, so reading the missing
	/// marker as "not idle" is what put someone at the desk of a machine switched on from away
	private static int IdleSeconds()
	{
		if (!IdleDaemons.Any(Running)) return Unknown;
		if (IdleInhibited()) return Unknown;

		string path = Path.Combine(CortanaEnvironment.Read("XDG_RUNTIME_DIR", "/tmp"), "cortana", "idle");
		if (!File.Exists(path)) return Unknown;

		try
		{
			DateTime written = File.GetLastWriteTime(path);
			if (written < _idleTrustedFrom) return Unknown;

			switch (File.ReadAllText(path).Trim())
			{
				case "0": return 0;
				case "1": break;
				default: return Unknown;
			}

			var since = (int)(DateTime.Now - written).TotalSeconds;
			return Math.Max(since, 1);
		}
		catch (IOException)
		{
			return Unknown;
		}
	}

	private static bool IdleInhibited()
	{
		string json = Run("busctl", "--json=short call org.freedesktop.login1 /org/freedesktop/login1 org.freedesktop.login1.Manager ListInhibitors");
		if (json is not { Length: > 2 }) return false;

		try
		{
			using JsonDocument document = JsonDocument.Parse(json);
			if (!document.RootElement.TryGetProperty("data", out JsonElement data) || data.GetArrayLength() == 0)
				return false;

			foreach (JsonElement entry in data[0].EnumerateArray())
			{
				if (entry.GetArrayLength() < 4) continue;

				string what = entry[0].GetString() ?? "";
				string mode = entry[3].GetString() ?? "";

				if (mode == "block" && what.Contains("idle", StringComparison.OrdinalIgnoreCase)) return true;
			}
		}
		catch (JsonException) { }

		return false;
	}

	private static bool ScreenLocked() =>
		Running("qs") && Run("qs", "-c caelestia ipc call lock isLocked")
			.Equals("true", StringComparison.OrdinalIgnoreCase);

	private static async Task MusicLoop()
	{
		while (true)
		{
			try
			{
				await FollowPlayer();
			}
			catch (Exception ex)
			{
				Log.Write("Activity", $"Music watch stopped: {ex.Message}");
			}

			lock (Gate)
			{
				_playing = null;
				_playerInstance = null;
			}
			Nudge();
			await Task.Delay(PollInterval);
		}
	}

	private static async Task FollowPlayer()
	{
		var start = new ProcessStartInfo("playerctl")
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};

		start.ArgumentList.Add("metadata");
		start.ArgumentList.Add("--follow");
		start.ArgumentList.Add("--format");
		start.ArgumentList.Add("{{playerInstance}}|{{status}}|{{artist}}|{{title}}|{{album}}");

		using Process? process = Process.Start(start);

		if (process == null) return;

		while (await process.StandardOutput.ReadLineAsync() is { } line)
		{
			int split = line.IndexOf('|');
			NowPlaying? next = split > 0 ? ParsePlayer(line[(split + 1)..]) : null;

			lock (Gate)
			{
				_playerInstance = next is null ? null : line[..split];
				if (_playing == next) continue;
				_playing = next;
			}

			Nudge();
		}

		await process.WaitForExitAsync();
	}

	private static NowPlaying? ParsePlayer(string line)
	{
		string[] parts = line.Split('|');
		if (parts.Length < 4) return null;

		string status = parts[0].Trim();
		if (status is not ("Playing" or "Paused")) return null;

		string artist = parts[1].Trim();
		string title = parts[2].Trim();
		string album = parts[3].Trim();
		if (title.Length == 0 && artist.Length == 0) return null;

		return _detail == ActivityDetail.NowPlaying
			? new NowPlaying(Empty(artist), Empty(title), Empty(album), status == "Paused")
			: new NowPlaying(null, null, null, status == "Paused");
	}

	private static string? Empty(string value) => value.Length == 0 ? null : value;

	private static void Nudge()
	{
		try
		{
			if (Wake.CurrentCount == 0) Wake.Release();
		}
		catch (SemaphoreFullException) { }
	}

	private static async Task DebounceLoop(Action<DesktopActivity> publish)
	{
		while (true)
		{
			await Wake.WaitAsync(Heartbeat);
			await Task.Delay(Debounce);
			Evaluate(publish);
		}
	}

	private static void Evaluate(Action<DesktopActivity> publish)
	{
		try
		{
			(string? window, bool fullscreen) = Hyprland ? ActiveWindow() : SessionWindow();
			(ActivityCategory category, bool known) = Categorise(window);

			string? subject = null;
			if (known && _detail != ActivityDetail.CategoryOnly)
				subject = Names.TryGetValue(window!, out string? name) ? name : window;

			DesktopActivity next;
			DateTimeOffset now = DateTimeOffset.Now;

			lock (Gate)
			{
				if (_locked) category = ActivityCategory.Locked;
				else if (_idleSeconds > 0) category = ActivityCategory.Away;

				bool changed = _reported is null
					|| _reported.Category != category
					|| _reported.Subject != subject
					|| _reported.Fullscreen != fullscreen
					|| _reported.Locked != _locked
					|| Math.Sign(_reported.IdleSeconds) != Math.Sign(_idleSeconds)
					|| _reported.Playing != _playing;

				if (!changed && now - _sent < Heartbeat) return;
				if (_reported is null || _reported.Category != category) _since = now;

				next = new DesktopActivity(category, subject, _detail, _since, _idleSeconds, _locked, fullscreen, _playing);
				_reported = next;
				_sent = now;
			}

			publish(next);
		}
		catch (Exception ex)
		{
			Log.Write("Activity", $"Could not read the active window: {ex.Message}");
		}
	}

	private static (ActivityCategory Category, bool Known) Categorise(string? window)
	{
		if (window is not { Length: > 0 }) return (ActivityCategory.Idle, false);
		if (Map.TryGetValue(window, out ActivityCategory mapped)) return (mapped, true);

		foreach ((string prefix, ActivityCategory category) in Map)
			if (window.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				return (category, true);

		return (ActivityCategory.Browsing, false);
	}

	private static bool Hyprland => Socket2() is not null;

	private static string? Socket2()
	{
		string runtime = CortanaEnvironment.Read("XDG_RUNTIME_DIR", "");
		if (runtime.Length == 0) return null;

		if (CortanaEnvironment.Read("HYPRLAND_INSTANCE_SIGNATURE") is { Length: > 0 } signature)
		{
			string named = Path.Combine(runtime, "hypr", signature, ".socket2.sock");
			if (File.Exists(named)) return named;
		}

		string root = Path.Combine(runtime, "hypr");
		if (!Directory.Exists(root)) return null;

		return Directory.EnumerateDirectories(root)
			.Select(instance => Path.Combine(instance, ".socket2.sock"))
			.Where(File.Exists)
			.OrderByDescending(File.GetLastWriteTimeUtc)
			.FirstOrDefault();
	}

	private static (string? Window, bool Fullscreen) SessionWindow()
	{
		if (Running("gamescope")) return ("gamescope", true);
		if (Run("pgrep", "-f steamapps/common").Length > 0) return ("steam_app", true);

		return (null, false);
	}

	private static bool Running(string process) => Run("pgrep", $"-x {process}").Length > 0;

	private static (string? Window, bool Fullscreen) ActiveWindow()
	{
		string instance = Socket2() is { } socket ? Path.GetFileName(Path.GetDirectoryName(socket)) ?? "" : "";
		string json = Run("hyprctl", instance.Length > 0 ? $"-i {instance} -j activewindow" : "-j activewindow");
		if (json is not { Length: > 2 }) return (null, false);

		using JsonDocument document = JsonDocument.Parse(json);
		JsonElement root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object) return (null, false);

		string? window = root.TryGetProperty("class", out JsonElement value) ? value.GetString() : null;
		if (window is not { Length: > 0 }) return (null, false);

		var fullscreen = false;
		if (root.TryGetProperty("fullscreen", out JsonElement state))
			fullscreen = state.ValueKind switch
			{
				JsonValueKind.True => true,
				JsonValueKind.Number => state.GetInt32() > 0,
				_ => false
			};

		return (window, fullscreen);
	}

	private static string Run(string file, string arguments)
	{
		using var process = Process.Start(new ProcessStartInfo(file, arguments)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true
		});

		if (process == null) return "";

		string output = process.StandardOutput.ReadToEnd();
		process.WaitForExit(3000);
		return output.Trim();
	}
}
