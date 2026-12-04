namespace CortanaWeb.Components.Layout;

internal static class NavigationLinks
{
	internal static IReadOnlyList<(string Href, string Label, string Icon, bool Primary)> Pages { get; } =
	[
		("", "Dashboard", "dashboard", true),
		("devices", "Devices", "devices", true),
		("sensors", "Sensors", "sensors", true),
		("pc-commands", "PC Commands", "computer", true),
		("core", "Core", "raspberry", false),
		("memory", "Memory", "memory", false),
		("utility", "Utility", "utility", false),
		("notes", "Notes", "note", false),
		("hardware", "Hardware", "subfunctions", false),
		("docs", "Docs", "logs", false),
		("logs", "Logs", "logs", false),
		("settings", "Settings", "settings", false)
	];
}
