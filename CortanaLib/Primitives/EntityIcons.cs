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
		new("cpu",      "CPU",      "cpu",       "hw-cpu",      "🖥️"),
		new("cpu-temp", "CPU Temp", "thermo",    "hw-cpu-temp", "🌡️"),
		new("gpu",      "GPU",      "gpu",       "hw-gpu",      "🎮"),
		new("gpu-temp", "GPU Temp", "thermo",    "hw-gpu-temp", "🌡️"),
		new("vram",     "VRAM",     "gpu",       "hw-vram",     "🎮"),
		new("ram",      "RAM",      "ram",       "hw-ram",      "🧠"),
		new("disk",     "Disk",     "disk",      "hw-disk",     "💾"),
		new("power",    "Power",    "zap",       "hw-power",    "⚡"),
		new("raspberry","Core",     "raspberry", "hw-cpu",      "🍓"),

		// Environment & status
		new("thermo",   "Temp",     "thermo",    "hw-cpu-temp", "🌡️"),
		new("drop",     "Humidity", "drop",      "hw-disk",     "💧"),
		new("sun",      "Light",    "sun",       "hw-power",    "☀️"),
		new("moon",     "Night",    "moon",      "hw-gpu",      "🌙"),
		new("motion",   "Motion",   "motion",    "hw-cpu",      "💠"),
		new("flask",    "CO2",      "flask",     "hw-ram",      "🧪"),
		new("germ",     "TVOC",     "germ",      "hw-power",    "☣️"),

		// Devices & controls
		new("lamp",     "Lamp",     "lamp",      "hw-power",    "💡"),
		new("computer", "PC",       "computer",  "hw-cpu",      "🖥️"),
		new("plug",     "Plug",     "plug",      "hw-ram",      "🔌"),
		new("switch",   "Switch",   "power",     "hw-cpu",      "⏻"),
		new("lock",     "Lock",     "lock",      "hw-disk",     "🔒"),
		new("bed",      "Sleep",    "bed",       "hw-gpu",      "🛌"),
		new("bell",     "Alert",    "bell",      "hw-alert",    "🔔")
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
