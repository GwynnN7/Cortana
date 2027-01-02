using System.Text.Json.Serialization;
using CortanaLib.Primitives;

namespace CortanaLib.Contracts;

public sealed record NotificationEntry(
	DateTimeOffset Timestamp,
	NotificationSource Source,
	NotificationLevel Level,
	string Message,
	string? Reason = null,
	string? Id = null,
	string? Version = null,
	string? Type = null,
	NotificationChannel? Target = null,
	NotificationCategory? Category = null,
	NotificationState State = NotificationState.Active,
	DateTimeOffset? ReadAt = null,
	DateTimeOffset? ResolvedAt = null,
	DateTimeOffset? ExpiresAt = null,
	string? ContextRef = null)
{
	[JsonIgnore]
	public NotificationCategory EffectiveCategory => Category ?? NotificationSettings.DefaultCategory(Source, Level);

	[JsonIgnore]
	public bool IsUnread => ReadAt is null && State == NotificationState.Active;
}

public sealed record NotificationEnvelope(NotificationChannel Channel, NotificationEntry Notification, bool Silent = false);

public sealed record NotificationListResponse(IReadOnlyList<NotificationEntry> Entries);

public sealed record AndroidStatus(
	bool Enabled,
	string StatusLine,
	DateTimeOffset Timestamp,
	string? InboxVersion = null,
	bool Quiet = false);

public sealed record IncomingNotification(
	string Type,
	string Message,
	NotificationLevel Level = NotificationLevel.Critical,
	NotificationCategory? Category = null,
	NotificationSource? Source = null,
	string? Reason = null,
	string? ContextRef = null);

public sealed record ChannelRouteRule(
	NotificationChannel Channel,
	bool Enabled,
	NotificationLevel MinLevel,
	IReadOnlyList<NotificationCategory> Categories,
	bool RespectSleep = true,
	bool RespectDesktopDnd = false,
	bool QuietWhenAtDesk = false);

public sealed record NotificationRoutingResponse(IReadOnlyList<ChannelRouteRule> Channels);

public enum JournalSeverity
{
	Info,
	Warning,
	Error
}

public sealed record JournalEntry(
	ServiceId Service,
	DateTimeOffset? Timestamp,
	int Priority,
	JournalSeverity Severity,
	string Message);

public sealed record JournalListResponse(IReadOnlyList<JournalEntry> Entries);
