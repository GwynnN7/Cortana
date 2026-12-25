namespace CortanaWeb.Components.Layout;

internal static class NavigationLinks
{
	internal static IReadOnlyList<(string Href, string Label, string Icon, bool Primary)> Pages { get; } =
	[
		("", "Dashboard", "dashboard", true),
		("devices", "Devices", "devices", true),
		("sensors", "Sensors", "sensors", true),
		("core", "Core", "raspberry", false),
		("hardware", "Hardware", "subfunctions", false),
		("memory", "Memory", "memory", false),
		("utility", "Utility", "utility", false),
		("notes", "Notes", "note", false),
		("docs", "Docs", "logs", false),
		("logs", "Logs", "logs", false),
		("settings", "Settings", "settings", false)
	];
}
