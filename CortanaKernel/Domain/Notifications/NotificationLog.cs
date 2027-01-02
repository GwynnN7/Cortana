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

/// Keeps the latest actionable entry for each source and type, plus a bounded Activity ring buffer for routine Info telemetry.
public sealed class NotificationLog(INotificationRepository? repository = null)
{
	private const int Capacity = 300;
	private const int ActivityCapacity = 200;
	private readonly Lock _gate = new();
	private string _version = Guid.NewGuid().ToString("N");
	private List<NotificationEntry> _entries = [.. (repository?.Load() ?? [])
		.Where(item => item.Id is not null && item.Version is not null)
		.OrderByDescending(item => item.Timestamp)
		.DistinctBy(item => item.Id)
		.Take(Capacity)
		.Select(entry => entry.Category is null
			? entry with { Category = NotificationSettings.DefaultCategory(entry.Source, entry.Level) }
			: entry)];
	private readonly List<NotificationEntry> _activity = [];

	public static string ComputeId(NotificationSource source, string? type, string message)
	{
		string key = type is { Length: > 0 } kind
			? $"{source}:type:{kind.Trim().ToLowerInvariant()}"
			: $"{source}:message:{message}";
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToLowerInvariant();
	}

	public Result<NotificationEntry> Add(NotificationEntry entry)
	{
		string id = ComputeId(entry.Source, entry.Type, entry.Message);
		NotificationCategory category = entry.Category ?? NotificationSettings.DefaultCategory(entry.Source, entry.Level);
		lock (_gate)
		{
			NotificationEntry nextEntry = entry with
			{
				Id = id,
				Version = Guid.NewGuid().ToString("N"),
				Category = category,
				State = NotificationState.Active,
				ReadAt = null,
				ResolvedAt = null
			};
			List<NotificationEntry> next = [nextEntry, .. _entries.Where(previous => previous.Id != id).Take(Capacity - 1)];
			return Save(next) ? Result.Ok(nextEntry) : Result.Fail<NotificationEntry>("Could not save notification");
		}
	}

	public NotificationEntry AddActivity(NotificationEntry entry)
	{
		string id = ComputeId(entry.Source, entry.Type, entry.Message);
		NotificationEntry recorded = entry with
		{
			Id = id,
			Version = Guid.NewGuid().ToString("N"),
			Category = NotificationCategory.Activity,
			State = NotificationState.Resolved,
			ReadAt = entry.Timestamp,
			ResolvedAt = entry.Timestamp
		};
		lock (_gate)
		{
			_activity.Insert(0, recorded);
			if (_activity.Count > ActivityCapacity) _activity.RemoveRange(ActivityCapacity, _activity.Count - ActivityCapacity);
		}
		return recorded;
	}

	public NotificationEntry? Resolve(NotificationSource source, string type, DateTimeOffset at)
	{
		string id = ComputeId(source, type, "");
		lock (_gate)
		{
			int index = _entries.FindIndex(entry => entry.Id == id && entry.State == NotificationState.Active);
			if (index < 0) return null;

			NotificationEntry current = _entries[index];
			NotificationEntry resolved = current with
			{
				Version = Guid.NewGuid().ToString("N"),
				State = NotificationState.Resolved,
				ResolvedAt = at,
				ReadAt = current.ReadAt ?? at
			};
			List<NotificationEntry> next = [.. _entries];
			next[index] = resolved;
			return Save(next) ? resolved : null;
		}
	}

	public bool MarkRead(string id, string version, DateTimeOffset at)
	{
		lock (_gate)
		{
			int index = _entries.FindIndex(entry => entry.Id == id && entry.Version == version);
			if (index < 0) return true;
			if (_entries[index].ReadAt is not null) return true;

			List<NotificationEntry> next = [.. _entries];
			next[index] = _entries[index] with { ReadAt = at };
			return Save(next);
		}
	}

	public bool MarkAllRead(DateTimeOffset at)
	{
		lock (_gate)
		{
			if (!_entries.Any(entry => entry.ReadAt is null)) return true;
			List<NotificationEntry> next = [.. _entries.Select(entry => entry.ReadAt is null ? entry with { ReadAt = at } : entry)];
			return Save(next);
		}
	}

	public IReadOnlyList<NotificationEntry> Recent(int limit = Capacity, bool activeOnly = false)
	{
		lock (_gate)
		{
			IEnumerable<NotificationEntry> query = activeOnly
				? _entries.Where(entry => entry.State == NotificationState.Active)
				: _entries;
			return [.. query.Take(Math.Clamp(limit, 1, Capacity))];
		}
	}

	public IReadOnlyList<NotificationEntry> RecentActivity(int limit = ActivityCapacity)
	{
		lock (_gate) return [.. _activity.Take(Math.Clamp(limit, 1, ActivityCapacity))];
	}

	public int UnreadCount
	{
		get { lock (_gate) return _entries.Count(entry => entry.IsUnread); }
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
	Task Deliver(NotificationEntry entry, bool silent = false, CancellationToken token = default);
}
