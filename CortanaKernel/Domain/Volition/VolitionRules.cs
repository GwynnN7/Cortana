using CortanaLib.Contracts;

namespace CortanaKernel.Domain.Volition;

public interface IVolitionRepository
{
	VolitionState Load();
	bool Save(VolitionState state);
}

public sealed class VolitionStore(IVolitionRepository repository)
{
	private readonly Lock _gate = new();
	private VolitionState _state = repository.Load();

	public VolitionState State
	{
		get { lock (_gate) return _state; }
	}

	public bool Update(Func<VolitionState, VolitionState> change)
	{
		lock (_gate)
		{
			VolitionState next = change(_state);
			if (!repository.Save(next)) return false;
			_state = next;
			return true;
		}
	}
}

public static class VolitionRules
{
	public static readonly TimeSpan GreetingWindow = TimeSpan.FromHours(3);

	public static bool Quiet(VolitionState state, DateTimeOffset now) =>
		state.QuietUntil is { } until && until > now;

	public static bool CanSpeak(VolitionState state, DateTimeOffset now, bool enabled, bool sleepMode) =>
		enabled && !sleepMode && !Quiet(state, now);

	public static bool ShouldGreet(VolitionState state, DateTimeOffset now, int morningHour,
		bool sleepMode, bool enabled, bool greetingEnabled)
	{
		if (!greetingEnabled || !CanSpeak(state, now, enabled, sleepMode)) return false;

		DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
		if (state.LastGreeted == today) return false;

		return InWindow(now, today, morningHour);
	}

	/// The wrap-up is written every day, whether or not she decides to say it out loud
	public static bool ShouldWrapUp(VolitionState state, DateTimeOffset now, int wrapupHour)
	{
		DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
		if (state.LastWrapped == today) return false;

		return InWindow(now, today, wrapupHour);
	}

	private static bool InWindow(DateTimeOffset now, DateOnly day, int hour)
	{
		var opens = new DateTimeOffset(day.Year, day.Month, day.Day, hour, 0, 0, now.Offset);
		return now >= opens && now < opens + GreetingWindow;
	}
}
