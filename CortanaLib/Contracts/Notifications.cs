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
	NotificationChannel? Target = null);

public sealed record NotificationEnvelope(NotificationChannel Channel, NotificationEntry Notification);

public sealed record NotificationListResponse(IReadOnlyList<NotificationEntry> Entries);

public sealed record AndroidStatus(bool Enabled, string StatusLine, DateTimeOffset Timestamp, string? InboxVersion = null);

public sealed record IncomingNotification(string Type, string Message, NotificationLevel Level = NotificationLevel.Messages);
