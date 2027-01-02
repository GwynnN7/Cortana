using System.Text.Json;
using System.Text.Json.Serialization;

namespace CortanaLib.Contracts;

/// A persistent conversation turn. `Ask` uses the same pipeline with Remember = false
public sealed record AskRequest(
	string Message,
	string Conversation = "default",
	string Author = "",
	bool Remember = true,
	bool Trusted = true);

public sealed record AskResponse(string Reply, string Conversation);

public sealed record AskDelta(string Text);

public sealed record AskError(string Error);

/// One stored turn, as any client would render it
public sealed record ChatTurn(bool Mine, string Text, DateTimeOffset At, bool FromNotification = false);

public sealed record ConversationResponse(string Conversation, IReadOnlyList<ChatTurn> Turns);

public sealed record ConversationSummary(string Id, string Title, DateTimeOffset UpdatedAt);

public sealed record ConversationListResponse(IReadOnlyList<ConversationSummary> Conversations);

public static class Conversations
{
	/// Every browser shares one conversation, so the dashboard is a channel Cortana can speak into
	public const string Web = "web";
}

public enum LlmFamily
{
	Flash,
	FlashLite,
	Gemma,
	Hydrogen,
	Helium
}

public sealed record ModelView(
	[property: JsonConverter(typeof(ModelFamilyJsonConverter))] LlmFamily Family,
	string Name, string ModelId, bool Current, bool Available);

internal sealed class ModelFamilyJsonConverter : JsonConverter<LlmFamily>
{
	private static readonly JsonConverter<LlmFamily> Names = (JsonConverter<LlmFamily>)
		new JsonStringEnumConverter<LlmFamily>().CreateConverter(typeof(LlmFamily), JsonSerializerOptions.Default);

	public override LlmFamily Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
		Names.Read(ref reader, typeToConvert, options);

	public override void Write(Utf8JsonWriter writer, LlmFamily value, JsonSerializerOptions options)
	{
		// Deployed clients accept new numeric enum values while names must be recognized.
		if (value is LlmFamily.Hydrogen or LlmFamily.Helium) writer.WriteNumberValue((int)value);
		else Names.Write(writer, value, options);
	}
}

public sealed record ModelListResponse(IReadOnlyList<ModelView> Models, string Current);

public sealed record ModelRequest(string Model);

public sealed record PromptRequest(string Prompt);

public enum AiPromptKey
{
	System,
	NotificationOpening,
	MorningGreeting,
	DailyWrapUp,
	OwnerChat,
	GuestChat,
	GuestTools
}

public sealed record AiPromptView(AiPromptKey Key, string Label, string Text, IReadOnlyList<string> Placeholders);

public sealed record AiPromptListResponse(IReadOnlyList<AiPromptView> Prompts);

public enum AiSettingKey
{
	Temperature,
	RememberedExchanges,
	DiscordSessionMinutes,
	HistorySampleMinutes,
	HistoryRetentionDays,
	PushEventSeconds,
	MemoryDepth,
	MemoryStateHours,
	WrapupHour,
	WrapupChance
}

public sealed record AiSettingView(AiSettingKey Setting, string Value);

public sealed record AiSettingListResponse(IReadOnlyList<AiSettingView> Settings);

public sealed record NumberRequest(double Value);

public sealed record VolitionState(
	DateTimeOffset? QuietUntil = null,
	DateOnly? LastGreeted = null,
	DateTimeOffset? LastSpokeAt = null,
	DateOnly? LastWrapped = null);

public sealed record QuietRequest(int Minutes);
