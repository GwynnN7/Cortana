using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaWeb.Services;

/// Shared severity and category presentation across Kiosk and Web Dashboard
public static class NotificationPresentation
{
	public static string LogClass(NotificationEntry entry) => entry switch
	{
		{ Level: NotificationLevel.Critical } => "log-critical",
		{ Level: NotificationLevel.Warning } => "log-warning",
		{ EffectiveCategory: NotificationCategory.Job } => "log-job",
		{ EffectiveCategory: NotificationCategory.Message } => "log-message",
		_ => "log-info"
	};

	public static string DockClass(NotificationEntry entry) => entry switch
	{
		{ Level: NotificationLevel.Critical } => "kiosk-alert-error",
		{ Level: NotificationLevel.Warning } => "kiosk-alert-warning",
		{ EffectiveCategory: NotificationCategory.Job } => "kiosk-alert-job",
		{ EffectiveCategory: NotificationCategory.Message } => "kiosk-alert-message",
		_ => "kiosk-alert-info"
	};

	public static string BellClass(IReadOnlyList<NotificationEntry> entries)
	{
		bool hasWarning = false;
		bool hasMessage = false;
		bool hasJob = false;
		bool anyUnread = false;

		foreach (NotificationEntry entry in entries)
		{
			if (!entry.IsUnread) continue;
			anyUnread = true;
			if (entry.Level == NotificationLevel.Critical) return "kiosk-bell-critical";
			if (entry.Level == NotificationLevel.Warning) hasWarning = true;
			else if (entry.EffectiveCategory == NotificationCategory.Job) hasJob = true;
			else if (entry.EffectiveCategory == NotificationCategory.Message) hasMessage = true;
		}

		if (hasWarning) return "kiosk-bell-warning";
		if (hasJob) return "kiosk-bell-job";
		if (hasMessage) return "kiosk-bell-message";
		return anyUnread ? "kiosk-bell-info" : "";
	}

	public static string AlertIcon(NotificationEntry entry) => entry switch
	{
		{ Level: NotificationLevel.Critical, EffectiveCategory: NotificationCategory.Alert or NotificationCategory.System } => "⚠️",
		{ Level: NotificationLevel.Critical } => "💬",
		{ Level: NotificationLevel.Warning, EffectiveCategory: NotificationCategory.Alert or NotificationCategory.System } => "⚠️",
		{ EffectiveCategory: NotificationCategory.Job } => "⚡",
		{ EffectiveCategory: NotificationCategory.Message } => "💬",
		_ => "🔔"
	};

	public static string JournalLogClass(JournalSeverity severity) => severity switch
	{
		JournalSeverity.Error => "log-critical",
		JournalSeverity.Warning => "log-warning",
		_ => "log-info"
	};

	/// Priority order for Kiosk Home dock:
	/// 1. Active Alert/System (Critical > Warning)
	/// 2. Unread Message/Job (Critical > Warning > Info)
	/// 3. Remaining active inbox items (newest first)
	public static NotificationEntry? PickDockEntry(IReadOnlyList<NotificationEntry> entries)
	{
		NotificationEntry? best = null;
		int bestRank = int.MinValue;

		foreach (NotificationEntry entry in entries)
		{
			if (entry.State != NotificationState.Active) continue;
			int rank = DockRank(entry);
			if (best is null || rank > bestRank || (rank == bestRank && entry.Timestamp > best.Timestamp))
			{
				best = entry;
				bestRank = rank;
			}
		}

		return best;
	}

	private static int DockRank(NotificationEntry entry)
	{
		bool alertOrSystem = entry.EffectiveCategory is NotificationCategory.Alert or NotificationCategory.System;
		if (alertOrSystem && entry.Level == NotificationLevel.Critical) return 100;
		if (entry.IsUnread && entry.Level == NotificationLevel.Critical) return 90;
		if (alertOrSystem && entry.Level == NotificationLevel.Warning) return 80;
		if (entry.IsUnread && entry.EffectiveCategory is NotificationCategory.Message or NotificationCategory.Job)
			return entry.Level == NotificationLevel.Warning ? 70 : 60;
		if (entry.IsUnread) return 50;
		return entry.Level == NotificationLevel.Critical ? 40 : entry.Level == NotificationLevel.Warning ? 30 : 10;
	}

	public static bool CanDismiss(NotificationEntry entry) =>
		!string.IsNullOrWhiteSpace(entry.Id) && !string.IsNullOrWhiteSpace(entry.Version);

	public static string EntryKey(NotificationEntry entry) =>
		$"{entry.Id}|{entry.Version}|{entry.Timestamp.UtcTicks}|{entry.Source}|{entry.Message}";

	public static (string Kind, string Target)? ParseContextRef(string? contextRef)
	{
		if (string.IsNullOrWhiteSpace(contextRef)) return null;
		int sep = contextRef.IndexOf(':');
		if (sep <= 0 || sep >= contextRef.Length - 1) return null;
		return (contextRef[..sep].Trim().ToLowerInvariant(), contextRef[(sep + 1)..].Trim());
	}
}
