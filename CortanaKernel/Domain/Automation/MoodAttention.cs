using CortanaLib.Contracts;

namespace CortanaKernel.Domain.Automation;

/// Tracks acknowledgement for each occurrence of a concern.
internal sealed class MoodAttention
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, MoodConcern> _active = new(StringComparer.OrdinalIgnoreCase);

	public IReadOnlyList<MoodConcern> Update(IReadOnlyDictionary<string, string> current)
	{
		lock (_gate)
		{
			foreach (string cleared in _active.Keys.Except(current.Keys, StringComparer.OrdinalIgnoreCase).ToArray())
				_active.Remove(cleared);

			foreach ((string key, string reason) in current)
				_active[key] = _active.TryGetValue(key, out MoodConcern? known)
					? known with { Reason = reason }
					: new MoodConcern(Guid.NewGuid().ToString("N"), reason);

			return [.. current.Keys.Select(key => _active[key])];
		}
	}

	public bool Acknowledge(string id)
	{
		lock (_gate)
		{
			string? key = _active.FirstOrDefault(entry => entry.Value.Id == id && !entry.Value.Acknowledged).Key;
			if (key is null) return false;

			_active[key] = _active[key] with { Acknowledged = true };
			return true;
		}
	}
}
