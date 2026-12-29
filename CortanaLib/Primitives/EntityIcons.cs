namespace CortanaLib.Primitives;

/// Metadata for a built-in selectable vector icon token ("icon:<id>") with an emoji fallback for plain-text clients.
public sealed record EntityIconSpec(
	string Id,
	string Label,
	string SvgName,
	string Tone,
	string Emoji)
{
	public string Token => $"{EntityIcons.Prefix}{Id}";
}

/// Shared catalog of selectable vector icons usable on sensors, devices, composites, and warnings.
/// Plain-text surfaces (Telegram, Discord, push notifications) resolve tokens to their Emoji fallback.
public static class EntityIcons
{
	public const string Prefix = "icon:";

	public static readonly IReadOnlyList<EntityIconSpec> All =
	[
		// Compute & hardware
		new("cpu",        "CPU",        "cpu",        "hw-cpu",      "🖥️"),
		new("cpu-temp",   "CPU Temp",   "thermo",     "hw-cpu-temp", "🌡️"),
		new("gpu",        "GPU",        "gpu",        "hw-gpu",      "🎮"),
		new("gpu-temp",   "GPU Temp",   "thermo",     "hw-gpu-temp", "🌡️"),
		new("vram",       "VRAM",       "gpu",        "hw-vram",     "🎮"),
		new("ram",        "RAM",        "ram",        "hw-ram",      "🧠"),
		new("disk",       "Disk",       "disk",       "hw-disk",     "💾"),
		new("power",      "Power",      "zap",        "hw-power",    "⚡"),
		new("raspberry",  "Core",       "raspberry",  "hw-cpu",      "🍓"),

		// Environment & air quality
		new("thermo",     "Temp",       "thermo",     "hw-cpu-temp", "🌡️"),
		new("drop",       "Humidity",   "drop",       "hw-disk",     "💧"),
		new("sun",        "Light",      "sun",        "hw-power",    "☀️"),
		new("moon",       "Night",      "moon",       "hw-gpu",      "🌙"),
		new("co2",        "CO₂",        "co2",        "hw-co2",      "☁️"),
		new("tvoc",       "TVOC",       "tvoc",       "hw-tvoc",     "☣️"),
		new("motion",     "Motion",     "motion",     "hw-cpu",      "💠"),
		new("air-alert",  "Air Alert",  "wind",       "hw-alert",    "💨"),
		new("flask",      "Lab",        "flask",      "hw-ram",      "🧪"),
		new("germ",       "Hazard",     "germ",       "hw-alert",    "☣️"),

		// Devices & room gear
		new("lamp",       "Lamp",       "lamp",       "hw-power",    "💡"),
		new("leds",       "LEDs",       "leds",       "hw-vram",     "✨"),
		new("computer",   "Computer",   "computer",   "hw-cpu",      "🖥️"),
		new("charger",    "Charger",    "charger",    "hw-ram",      "🔌"),
		new("plug",       "Plug",       "plug",       "hw-ram",      "🔌"),
		new("stereo",     "Stereo",     "stereo",     "hw-disk",     "🔈"),
		new("guitar-amp", "Amplifier",  "guitar-amp", "hw-amp",      "🔊"),
		new("equalizer",  "Equalizer",  "equalizer",  "hw-amp",      "🎚️"),
		new("amp",        "Guitar",     "amp",        "hw-amp",      "🎸"),
		new("switch",     "Switch",     "power",      "hw-cpu",      "⏻"),

		// Presence, activity & state
		new("presence",   "Presence",   "user",       "hw-cpu",      "🚶"),
		new("away",       "Away",       "user-off",   "hw-muted",    "🫥"),
		new("activity",   "Activity",   "mouse",      "hw-ram",      "🖱️"),
		new("gaming",     "Gaming",     "gamepad",    "hw-gpu",      "🎮"),
		new("fullscreen", "Fullscreen", "fullscreen", "hw-cpu",      "🎬"),
		new("window",     "Windowed",   "window",     "hw-muted",    "🪟"),
		new("lock",       "Locked",     "lock",       "hw-disk",     "🔒"),
		new("unlock",     "Unlocked",   "unlock",     "hw-muted",    "🔓"),
		new("bed",        "Sleep",      "bed",        "hw-gpu",      "🛌"),
		new("eye",        "Awake",      "eye",        "hw-muted",    "👁️"),
		new("robot",      "Auto",       "robot",      "hw-cpu",      "🤖"),
		new("bell",       "Alert",      "bell",       "hw-alert",    "🔔"),

		// Services
		new("kernel",     "Kernel",     "brain",      "hw-kernel",   "🧠"),
		new("telegram",   "Telegram",   "send",       "hw-disk",     "✈️"),
		new("discord",    "Discord",    "chat",       "hw-gpu",      "💬"),
		new("web",        "Web",        "globe",      "hw-ram",      "🌐")
	];

	private static readonly Dictionary<string, EntityIconSpec> ById =
		All.ToDictionary(spec => spec.Id, StringComparer.OrdinalIgnoreCase);

	public static bool IsToken(string? value) =>
		value is { Length: > 5 } && value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

	public static bool TryResolve(string? value, out EntityIconSpec spec)
	{
		if (IsToken(value) && ById.TryGetValue(value![Prefix.Length..].Trim(), out EntityIconSpec? found))
		{
			spec = found;
			return true;
		}
		spec = null!;
		return false;
	}

	/// Returns the emoji fallback when the value is a vector icon token, or the raw string otherwise.
	public static string ToPlainText(string? value) =>
		TryResolve(value, out EntityIconSpec spec) ? spec.Emoji : value ?? "";
}
