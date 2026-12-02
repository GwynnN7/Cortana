using CortanaLib.Contracts;

namespace CortanaKernel.Domain.Scheduling;

public interface IScheduleRepository
{
	IReadOnlyList<Schedule> Load();
	bool Save(IReadOnlyList<Schedule> schedules);
}

public static class ScheduleTiming
{
	public static TimeSpan MissedGrace { get; } = TimeSpan.FromHours(1);

	public static DateTimeOffset? NextRun(Schedule schedule, DateTimeOffset now, TimeZoneInfo zone)
	{
		if (!schedule.Enabled) return null;

		return schedule.Trigger switch
		{
			ScheduleTrigger.Once => schedule.LastRun is null ? schedule.At : null,
			ScheduleTrigger.Interval when schedule.IntervalSeconds > 0 => IntervalAt(schedule, now, next: true),
			ScheduleTrigger.Daily or ScheduleTrigger.Weekly => CalendarAt(schedule, Latest(now, CalendarAnchor(schedule)), zone, next: true),
			_ => null
		};
	}

	/// Find the occurrence at or before now independently of the next one displayed to clients.
	public static DateTimeOffset? Due(Schedule schedule, DateTimeOffset now, TimeZoneInfo zone)
	{
		if (!schedule.Enabled) return null;

		if (schedule.Trigger == ScheduleTrigger.Once)
			return schedule.LastRun is null && schedule.At <= now ? schedule.At : null;

		if (schedule.Trigger == ScheduleTrigger.Interval && schedule.IntervalSeconds > 0)
			return IntervalAt(schedule, now, next: false);

		if (schedule.Trigger is not (ScheduleTrigger.Daily or ScheduleTrigger.Weekly)) return null;

		DateTimeOffset? previous = CalendarAt(schedule, now, zone, next: false);
		return previous > CalendarAnchor(schedule) && now - previous <= MissedGrace ? previous : null;
	}

	public static bool ShouldFireOnEvent(Schedule schedule, ScheduleEvent raised, DateTimeOffset now)
	{
		if (!schedule.Enabled || schedule.Trigger != ScheduleTrigger.Event || schedule.Event != raised) return false;
		if (schedule.RunOnce && schedule.LastRun != null) return false;

		return schedule.MinimumIntervalSeconds <= 0 || schedule.LastRun is not { } last
			|| now - last >= TimeSpan.FromSeconds(schedule.MinimumIntervalSeconds);
	}

	private static DateTimeOffset CalendarAnchor(Schedule schedule) =>
		Latest(schedule.EnabledAt ?? schedule.CreatedAt, schedule.LastOccurrence ?? schedule.CreatedAt);

	private static DateTimeOffset Latest(DateTimeOffset first, DateTimeOffset second) => first >= second ? first : second;

	private static DateTimeOffset? IntervalAt(Schedule schedule, DateTimeOffset now, bool next)
	{
		var interval = TimeSpan.FromSeconds(schedule.IntervalSeconds);
		DateTimeOffset anchor = schedule.LastRun ?? schedule.CreatedAt;
		long elapsed = (now - anchor).Ticks;
		long count = Math.Max(0, elapsed / interval.Ticks);
		if (next) count++;
		return count == 0 ? null : anchor.AddTicks(count * interval.Ticks);
	}

	private static DateTimeOffset? CalendarAt(Schedule schedule, DateTimeOffset now, TimeZoneInfo zone, bool next)
	{
		if (schedule.Hour is < 0 or > 23 || schedule.Minute is < 0 or > 59) return null;
		int direction = next ? 1 : -1;
		DateTime day = TimeZoneInfo.ConvertTime(now, zone).Date;
		DayOfWeek? weekday = schedule.Trigger == ScheduleTrigger.Weekly ? schedule.Day : null;
		if (schedule.Trigger == ScheduleTrigger.Weekly && (weekday is null || !Enum.IsDefined(weekday.Value))) return null;

		for (int offset = 0; offset <= 7; offset++)
		{
			DateTime date = day.AddDays(offset * direction);
			if (weekday.HasValue && date.DayOfWeek != weekday.Value) continue;

			DateTime wall = date.AddHours(schedule.Hour).AddMinutes(schedule.Minute);
			// A gap runs at the first valid minute. During a fold, use the earlier instant once.
			while (zone.IsInvalidTime(wall)) wall = wall.AddMinutes(1);
			TimeSpan offsetAtWall = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
			var candidate = new DateTimeOffset(wall, offsetAtWall);
			if (next ? candidate > now : candidate <= now) return candidate;
		}

		return null;
	}
}
