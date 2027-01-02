using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Ai;

public enum ChatRole
{
	User,
	Assistant
}

/// Text keeps the author prefix the model reads; Author is kept apart so a client can strip it
public sealed record ChatMessage(ChatRole Role, string Text, DateTimeOffset At, string Author = "");

public sealed record Conversation(string Id, IReadOnlyList<ChatMessage> Messages, DateTimeOffset LastUsed,
	NotificationEntry? Notification = null, bool NotificationIntroduced = false);

public interface IConversationRepository
{
	Conversation? Load(string id);
	bool Save(Conversation conversation);
	bool Delete(string id);
	IReadOnlyList<string> Ids();
}

/// What the AI domain hands to a provider
/// Model restricts generation to one family; Families restricts generation to an ordered fallback chain.
/// Chat uses the configured family and its fallback chain when neither is set.
public sealed record AiRequest(
	string SystemPrompt,
	IReadOnlyList<ChatMessage> History,
	string Message,
	IReadOnlyList<AiToolDescriptor> Tools,
	double Temperature,
	LlmFamily? Model = null,
	IReadOnlyList<LlmFamily>? Families = null);

public sealed record AiToolDescriptor(string Name, string Description, IReadOnlyList<AiToolParameter> Parameters);

public sealed record AiToolParameter(string Name, string Description, AiParameterType Type, bool Required);

public enum AiParameterType
{
	String,
	Integer,
	Number,
	Boolean
}

public sealed record AiToolCall(string Name, IReadOnlyDictionary<string, string> Arguments);

public interface IAiProvider
{
	bool IsConfigured { get; }
	string ModelName { get; }
	IReadOnlyList<ModelView> Models();
	Result<string> SelectModel(string model);

	Task<Result<string>> Complete(
		AiRequest request,
		Func<AiToolCall, Task<string>> invokeTool,
		CancellationToken token = default,
		Func<string, Task>? onChunk = null);
}
