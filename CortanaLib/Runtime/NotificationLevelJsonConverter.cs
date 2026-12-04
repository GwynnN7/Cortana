using System.Text.Json;
using System.Text.Json.Serialization;
using CortanaLib.Primitives;

namespace CortanaLib.Runtime;

/// Reads the level formerly named Alert, so stored inboxes, warnings and older clients stay valid
public sealed class NotificationLevelJsonConverter : JsonConverter<NotificationLevel>
{
	private const string FormerName = "Alert";

	public override NotificationLevel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
	{
		if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number) && Enum.IsDefined((NotificationLevel)number))
			return (NotificationLevel)number;

		string? name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
		if (string.Equals(name, FormerName, StringComparison.OrdinalIgnoreCase)) return NotificationLevel.Messages;
		if (name is not null && Enum.TryParse(name, true, out NotificationLevel level) && Enum.IsDefined(level)) return level;

		throw new JsonException($"Unknown notification level '{name}'");
	}

	public override void Write(Utf8JsonWriter writer, NotificationLevel value, JsonSerializerOptions options) =>
		writer.WriteStringValue(value.ToString());
}
