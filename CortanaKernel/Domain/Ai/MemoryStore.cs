using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Ai;

public interface IMemoryRepository
{
	IReadOnlyList<MemoryEntry> Load();
	bool Save(IReadOnlyList<MemoryEntry> memories);
}

public sealed class MemoryStore(IMemoryRepository repository)
{
	private const int Capacity = 300;

	/// How long the wrap-ups stay. Long enough to notice a rhythm, short enough not to become history
	private static readonly TimeSpan DayLifetime = TimeSpan.FromDays(7);

	private List<MemoryEntry> _memories = [.. repository.Load().Where(entry => entry is not { Kind: MemoryKind.Day, Source: "wrapup" })];
	private readonly Lock _gate = new();

	/// An expired memory is not a memory. Pruning only runs at midnight, and until it did, a state that
	/// had already lapsed still showed on the Memory page and read as something she currently believes
	public IReadOnlyList<MemoryEntry> All()
	{
		DateTimeOffset now = DateTimeOffset.Now;

		lock (_gate)
			return [.. _memories.Where(memory => memory.ExpiresAt is not { } expires || expires > now)
				.OrderByDescending(memory => memory.CreatedAt)];
	}

	public Result<MemoryEntry> Remember(string text, MemoryKind kind, string source, TimeSpan stateLifetime)
	{
		string trimmed = (text ?? "").ReplaceLineEndings(" ").Trim();
		if (trimmed.Length == 0) return Result.Fail<MemoryEntry>("Nothing to remember");
		if (trimmed.Length > 400) return Result.Fail<MemoryEntry>("That is too long to remember, keep it to a sentence");

		DateTimeOffset now = DateTimeOffset.Now;

		lock (_gate)
		{
			List<MemoryEntry> next =
			[
				.. _memories.Where(memory => (memory.ExpiresAt is not { } lapsed || lapsed > now)
					&& (kind != MemoryKind.State || memory.Kind != MemoryKind.State))
			];

			if (next.FirstOrDefault(memory => string.Equals(memory.Text, trimmed, StringComparison.OrdinalIgnoreCase)) is { } existing)
				return Result.Fail<MemoryEntry>($"Already remembered that on {existing.CreatedAt:dd MMM}");

			DateTimeOffset? expires = kind switch
			{
				MemoryKind.State => now + stateLifetime,
				MemoryKind.Day => now + DayLifetime,
				_ => null
			};

			var entry = new MemoryEntry(Guid.NewGuid().ToString("N")[..8], trimmed, kind, source, now, now, 0, expires);
			next.Add(entry);
			if (next.Count > Capacity) next.Remove(next.MinBy(memory => Score(memory, [], now))!);
			return Commit(next) ? Result.Ok(entry) : Result.Fail<MemoryEntry>("Could not save the memory");
		}
	}

	public IReadOnlyList<MemoryEntry> Recall(string query, int limit)
	{
		if (limit <= 0) return [];

		string[] words = [.. query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
		DateTimeOffset now = DateTimeOffset.Now;

		lock (_gate)
		{
			List<MemoryEntry> found =
			[
				.. _memories
					.Where(memory => memory.ExpiresAt is not { } expires || expires > now)
					.OrderByDescending(memory => Score(memory, words, now))
					.Take(limit)
			];

			if (found.Count == 0) return found;
			Dictionary<string, MemoryEntry> used = found.ToDictionary(memory => memory.Id,
				memory => memory with { LastUsedAt = now, Uses = memory.Uses + 1 });
			if (!Commit([.. _memories.Select(memory => used.GetValueOrDefault(memory.Id, memory))])) return found;
			return [.. found.Select(memory => used[memory.Id])];
		}
	}

	public Result<string> Forget(string id)
	{
		lock (_gate)
		{
			List<MemoryEntry> next = [.. _memories.Where(memory => memory.Id != id)];
			if (next.Count == _memories.Count) return Result.Fail<string>($"No memory with id '{id}'");
			return Commit(next) ? Result.Ok("Forgotten") : Result.Fail<string>("Could not save memories");
		}
	}

	public int Prune()
	{
		DateTimeOffset now = DateTimeOffset.Now;

		lock (_gate)
		{
			List<MemoryEntry> next = [.. _memories.Where(memory => memory.ExpiresAt is not { } expires || expires > now)];
			int removed = _memories.Count - next.Count;
			return removed > 0 && Commit(next) ? removed : 0;
		}
	}

	private bool Commit(List<MemoryEntry> next)
	{
		if (!repository.Save(next)) return false;
		_memories = next;
		return true;
	}

	private static double Score(MemoryEntry memory, string[] words, DateTimeOffset now)
	{
		double age = Math.Max((now - memory.LastUsedAt).TotalDays, 0);
		double weight = (memory.Uses + 1) / (1 + age / 30);

		if (memory.Kind == MemoryKind.Preference) weight *= 1.5;
		if (memory.Kind == MemoryKind.State) weight += 20;
		if (words.Length == 0) return weight;

		string text = memory.Text.ToLowerInvariant();
		int hits = words.Count(word => word.Length > 2 && text.Contains(word));

		return weight + hits * 4;
	}
}
