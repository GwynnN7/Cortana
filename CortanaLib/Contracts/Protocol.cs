namespace CortanaLib.Contracts;

public static class Wire
{
	public const string Magic = "cortana";
	public const int Version = 1;

	public const string Hello = "hello";
	public const string Reading = "reading";
	public const string Facts = "facts";
	public const string Ping = "ping";
	public const string Reply = "reply";
	public const string OutputResult = "output-result";
	public const string OutputAcknowledgements = "OutputAcknowledgements";
	public const string ReminderResult = "reminder-result";
	public const string Activity = "activity";
	public const string Command = "command";
	public const string Welcome = "welcome";
}

public sealed record SourceHello(
	string Type,
	string Magic,
	int Version,
	string Source,
	SourceKind Kind,
	IReadOnlyList<string> Outputs,
	IReadOnlyList<string> Inputs,
	IReadOnlyDictionary<string, string>? Facts = null,
	IReadOnlyList<string>? Capabilities = null,
	IReadOnlyList<string>? PulseOutputs = null,
	IReadOnlyList<string>? PulseOnlyOutputs = null);

/// How a source updates what it says about itself, without reconnecting
public sealed record SourceDescription(
	string Type,
	IReadOnlyDictionary<string, string> Values);

public sealed record SourceReading(
	string Type,
	IReadOnlyDictionary<string, double> Values);

public sealed record SourceWelcome(
	string Type,
	bool Accepted,
	string Detail,
	bool TypedFacts = false);

public sealed record SourceCommand(
	string Type,
	string Id,
	string Device,
	string State,
	string? RequestId = null,
	bool Pulse = false);

public sealed record SourceOutputResult(string Type, string RequestId, bool Ok, string? Error = null);

public sealed record AgentCommand(string Id, string Command, string Argument, DateTimeOffset? ExpiresAt = null);

public sealed record AgentReply(string Type, string Id, string Text, DesktopCommandStatus? Status = null);

public sealed record AgentActivity(string Type, DesktopActivity Activity);

public enum DesktopCommandStatus
{
	Sent,
	Completed,
	Disconnected,
	TimedOut,
	Failed,
	Unsupported,
	NoPlayer,
	Canceled,
	Dismissed,
	Expired
}

public sealed record DesktopCommandOutcome(string Command, DesktopCommandStatus Status, string Detail, DateTimeOffset At);

public sealed record DesktopLinkView(
	bool Connected,
	DateTimeOffset? ConnectedSince,
	DateTimeOffset? LastReadingAt,
	DateTimeOffset? LastFactsAt,
	IReadOnlyDictionary<string, double> LastReadings,
	DesktopCommandOutcome? LastCommand,
	IReadOnlyList<string> Capabilities);
