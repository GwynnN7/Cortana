using System.Security.Cryptography;
using System.Text;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Notifications;

public interface INotificationRepository
{
	IReadOnlyList<NotificationEntry> Load();
	bool Save(IReadOnlyList<NotificationEntry> entries);
}

/// Keeps the latest entry for each source and type. Each replacement has a new version.
public sealed class NotificationLog(INotificationRepository? repository = null)
{
	private const int Capacity = 300;
	private readonly Lock _gate = new();
	private string _version = Guid.NewGuid().ToString("N");
	private List<NotificationEntry> _entries = [.. (repository?.Load() ?? []).Where(item =>
		item.Id is not null && item.Version is not null && !IsLegacyDesktopConnection(item))
		.OrderByDescending(item => item.Timestamp).DistinctBy(item => item.Id).Take(Capacity).Select(FriendlyAvailability)];

	private static NotificationEntry FriendlyAvailability(NotificationEntry entry)
	{
		if (entry.Source != NotificationSource.Sensors || entry.Type is not { } type
			|| !type.StartsWith(NotificationSettings.AvailabilityTypePrefix, StringComparison.OrdinalIgnoreCase)) return entry;
		string source = type[NotificationSettings.AvailabilityTypePrefix.Length..];
		string name = SourceLabels.Name(source);
		if (entry.Message.Equals($"{source} offline", StringComparison.OrdinalIgnoreCase))
			return entry with { Message = $"{name} offline", Reason = $"{name} lost its connection to Cortana" };
		if (entry.Message.Equals($"{source} online", StringComparison.OrdinalIgnoreCase))
			return entry with { Message = $"{name} online", Reason = $"{name} connected to Cortana" };
		return entry;
	}

	private static bool IsLegacyDesktopConnection(NotificationEntry entry) =>
		entry is { Source: NotificationSource.Computer, Type: "desktop-connection",
			Reason: "the desktop agent connected" or "the desktop agent disconnected" };

	public Result<NotificationEntry> Add(NotificationEntry entry)
	{
		string key = entry.Type is { } type ? $"{entry.Source}:type:{type.Trim().ToLowerInvariant()}" : $"{entry.Source}:message:{entry.Message}";
		string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToLowerInvariant();
		lock (_gate)
		{
			entry = entry with { Id = id, Version = Guid.NewGuid().ToString("N") };
			List<NotificationEntry> next = [entry, .. _entries.Where(previous => previous.Id != id).Take(Capacity - 1)];
			return Save(next) ? Result.Ok(entry) : Result.Fail<NotificationEntry>("Could not save notification");
		}
	}

	public IReadOnlyList<NotificationEntry> Recent(int limit = Capacity)
	{
		lock (_gate) return [.. _entries.Take(Math.Clamp(limit, 1, Capacity))];
	}

	public string Version { get { lock (_gate) return _version; } }

	public NotificationEntry? Find(string id, string version)
	{
		lock (_gate) return _entries.FirstOrDefault(entry => entry.Id == id && entry.Version == version);
	}

	public bool Dismiss(string id, string version)
	{
		lock (_gate)
		{
			List<NotificationEntry> next = [.. _entries.Where(entry => entry.Id != id || entry.Version != version)];
			return next.Count == _entries.Count || Save(next);
		}
	}

	public bool Clear()
	{
		lock (_gate) return Save([]);
	}

	private bool Save(List<NotificationEntry> entries)
	{
		if (repository is not null && !repository.Save(entries)) return false;
		_entries = entries;
		_version = Guid.NewGuid().ToString("N");
		return true;
	}
}

public interface INotificationSink
{
	NotificationChannel Channel { get; }
	Task Deliver(NotificationEntry entry, CancellationToken token = default);
}
