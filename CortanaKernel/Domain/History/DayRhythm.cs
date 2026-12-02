using CortanaLib.Contracts;

namespace CortanaKernel.Domain.History;

public interface IRhythmRepository
{
	IReadOnlyList<DaySummary> Load(int days);
	bool Save(DaySummary day);
}

/// What a day looked like, reduced to the few numbers a rhythm is made of
public static class DayRhythm
{
	/// The median of a set of minute-of-day readings, which one late night cannot move
	public static int? Usual(IEnumerable<int?> minutes)
	{
		int[] known = [.. minutes.Where(minute => minute.HasValue).Select(minute => minute!.Value).Order()];
		return known.Length == 0 ? null : known[known.Length / 2];
	}

	public static string Spell(int? minute) =>
		minute is { } value ? $"{value / 60:00}:{value % 60:00}" : "never";
}
