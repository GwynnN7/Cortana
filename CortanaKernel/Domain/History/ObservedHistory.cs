using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.History;

internal static class ObservedHistory
{
	private static readonly TimeSpan LongestInterval = TimeSpan.FromMinutes(65);

	public static (DateTimeOffset From, DateTimeOffset To) Day(DateOnly date, TimeZoneInfo zone) =>
		(Midnight(date, zone), Midnight(date.AddDays(1), zone));

	private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone)
	{
		DateTime wall = day.ToDateTime(TimeOnly.MinValue);
		while (zone.IsInvalidTime(wall)) wall = wall.AddMinutes(1);
		TimeSpan offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
		return new DateTimeOffset(wall, offset);
	}

	public static IEnumerable<ObservedInterval> Intervals(IReadOnlyList<HistorySample> rows, DateTimeOffset from, DateTimeOffset to)
	{
		for (int i = 1; i < rows.Count; i++)
		{
			HistorySample left = rows[i - 1];
			HistorySample right = rows[i];
			TimeSpan elapsed = right.At - left.At;
			if (left.TimeUncertain || right.TimeUncertain || elapsed <= TimeSpan.Zero || elapsed > LongestInterval) continue;

			DateTimeOffset start = left.At > from ? left.At : from;
			DateTimeOffset end = right.At < to ? right.At : to;
			if (end > start) yield return new ObservedInterval(left, right, start, end);
		}
	}

	public static double Minutes(IEnumerable<ObservedInterval> intervals, string metric, Func<double, bool> matches) =>
		Round(intervals.Where(interval => interval.Get(metric) is { } value && matches(value)).Sum(interval => interval.Minutes));

	public static HistoryCoverage Coverage(IReadOnlyList<HistorySample> rows, IEnumerable<ObservedInterval> intervals,
		DateTimeOffset from, DateTimeOffset to) => new(
		Round(intervals.Sum(interval => interval.Minutes)), Round((to - from).TotalMinutes),
		rows.Count(row => row.TimeUncertain && row.At >= from && row.At < to));

	public static int? Transition(IReadOnlyList<ObservedInterval> intervals, string metric, TimeZoneInfo zone, bool rising)
	{
		IEnumerable<ObservedInterval> ordered = rising ? intervals : intervals.Reverse();
		foreach (ObservedInterval interval in ordered)
		{
			if (interval.Get(metric) is not { } left || interval.Right.Values.GetValueOrDefault(metric) is not { } right) continue;
			if (rising ? left >= 0.5 || right < 0.5 : left < 0.5 || right >= 0.5) continue;

			DateTimeOffset at = TimeZoneInfo.ConvertTime(interval.Right.At, zone);
			return at.Hour * 60 + at.Minute;
		}

		return null;
	}

	public static DesktopSessions Desktop(IReadOnlyList<HistorySample> rows, DateTimeOffset from, DateTimeOffset to,
		TimeZoneInfo zone, string roomMetric, string unit)
	{
		ObservedInterval[] intervals = [.. Intervals(rows, from, to).Where(interval => interval.Get("activity").HasValue)];
		var bins = new (double Observed, double Coding, double Gaming)[7, 24];
		var sessions = new List<DesktopSession>();
		var current = new List<ObservedInterval>();

		foreach (ObservedInterval interval in intervals)
		{
			var category = (ActivityCategory)(int)interval.Get("activity")!.Value;
			for (DateTimeOffset cursor = interval.Start; cursor < interval.End;)
			{
				DateTimeOffset local = TimeZoneInfo.ConvertTime(cursor, zone);
				DateTimeOffset boundary = cursor.AddTicks(TimeSpan.TicksPerHour - local.Ticks % TimeSpan.TicksPerHour);
				DateTimeOffset next = boundary < interval.End ? boundary : interval.End;
				double minutes = (next - cursor).TotalMinutes;
				ref var bin = ref bins[(int)local.DayOfWeek, local.Hour];
				bin.Observed += minutes;
				if (category == ActivityCategory.Coding) bin.Coding += minutes;
				if (category == ActivityCategory.Gaming) bin.Gaming += minutes;
				cursor = next;
			}

			if (current.Count > 0 && (current[^1].End != interval.Start || current[0].Get("activity") != interval.Get("activity")))
				Finish();

			if (category is ActivityCategory.Coding or ActivityCategory.Gaming) current.Add(interval);
		}

		Finish();
		DesktopHour[] hours =
		[
			.. from weekday in Enum.GetValues<DayOfWeek>()
			from hour in Enumerable.Range(0, 24)
			let bin = bins[(int)weekday, hour]
			select new DesktopHour(weekday, hour, Round(bin.Observed), Round(bin.Coding), Round(bin.Gaming))
		];
		return new DesktopSessions(from, to, Coverage(rows, intervals, from, to), [.. sessions.AsEnumerable().Reverse()], hours);

		void Finish()
		{
			if (current.Count == 0) return;

			double? first = current[0].Left.Values.GetValueOrDefault(roomMetric);
			double? last = current[^1].Right.Values.GetValueOrDefault(roomMetric);
			sessions.Add(new DesktopSession((ActivityCategory)(int)current[0].Get("activity")!.Value,
				current[0].Start, current[^1].End, Round(current.Sum(interval => interval.Minutes)), roomMetric, unit,
				first is { } start && last is { } end ? Round(end - start) : null));
			current.Clear();
		}
	}

	private static double Round(double value) => Math.Round(value, 1);
}

internal sealed record ObservedInterval(HistorySample Left, HistorySample Right, DateTimeOffset Start, DateTimeOffset End)
{
	public double Minutes => (End - Start).TotalMinutes;

	public double? Get(string metric) =>
		Right.Values.GetValueOrDefault(metric).HasValue ? Left.Values.GetValueOrDefault(metric) : null;
}
