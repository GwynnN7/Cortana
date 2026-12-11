using CortanaLib.Primitives;

namespace CortanaWeb.Models;

internal static class SourceLabels
{
	internal static string Name(string id, string? name) => id.ToLowerInvariant() switch
	{
		SourceIds.Computer => "Computer",
		SourceIds.Raspberry => "Raspberry Pi",
		SourceIds.Kernel => "Cortana",
		"esp32-outputs" => "Outputs",
		_ => Capitalize(string.IsNullOrWhiteSpace(name) ? id : name)
	};

	private static string Capitalize(string label) =>
		label.Length == 0 ? label : char.ToUpperInvariant(label[0]) + label[1..];
}
