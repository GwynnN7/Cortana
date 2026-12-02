using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Automation;

public readonly record struct MoodInput(
	bool SleepMode,
	bool ComputerConnected,
	double MachineLoad,
	bool MotionActive,
	DateTimeOffset? LastMotionAt,
	ActivityCategory? Activity,
	bool Fullscreen,
	bool DesktopBusy,
	DateTimeOffset? ComputerSeenAt,
	DateTimeOffset Now);

public static class MoodRules
{
	public static readonly TimeSpan AloneAfter = TimeSpan.FromHours(3);

	/// The computer being off for this long is what makes an empty desk boring rather than momentary
	public static readonly TimeSpan OffAWhile = TimeSpan.FromMinutes(45);

	private static readonly ActivityCategory[] AtThePc = [ActivityCategory.Coding, ActivityCategory.Browsing, ActivityCategory.Studying];

	private const double QuietLoad = 70;

	public static Mood NonWorried(MoodInput input)
	{
		if (input.SleepMode) return Mood.Resting;

		if (input.ComputerConnected && (input.DesktopBusy || input.Fullscreen || input.Activity == ActivityCategory.Media)) return Mood.Watching;
		if (input.ComputerConnected && input.MachineLoad >= QuietLoad) return Mood.Watching;

		if (input.ComputerConnected && input.Activity is { } doing && AtThePc.Contains(doing)) return Mood.Happy;

		if (Away(input) && !input.MotionActive &&
			(input.LastMotionAt is null || input.Now - input.LastMotionAt.Value >= AloneAfter))
			return Mood.Alone;

		if (Away(input)) return Mood.Bored;

		return Mood.Calm;
	}

	/// Nobody is using the computer: either the desk is locked, or the machine has been off a while
	private static bool Away(MoodInput input) =>
		input.Activity is ActivityCategory.Away or ActivityCategory.Locked
		|| (!input.ComputerConnected &&
			(input.ComputerSeenAt is null || input.Now - input.ComputerSeenAt.Value >= OffAWhile));

	public static string Label(Mood mood, MoodInput input) => (mood, input.Activity) switch
	{
		(Mood.Watching, ActivityCategory.Gaming) => "Watching · gaming",
		(Mood.Watching, ActivityCategory.Media) => "Watching · media",
		(Mood.Watching, _) when input.Fullscreen => "Watching · fullscreen",
		(Mood.Watching, _) => "Watching · high load",
		(Mood.Happy, { } activity) => $"Happy · {activity.ToString().ToLowerInvariant()}",
		_ => mood.ToString()
	};

	public static string Explain(Mood mood, MoodInput input) => mood switch
	{
		Mood.Resting => "Sleep mode is active",
		Mood.Watching when input.Activity == ActivityCategory.Gaming => "A game is running",
		Mood.Watching when input.Activity == ActivityCategory.Media => "Media is playing",
		Mood.Watching when input.Fullscreen => "The desktop is in fullscreen mode",
		Mood.Watching => $"Desktop CPU usage is {input.MachineLoad:F0}%",
		Mood.Happy => $"The desktop is active · {input.Activity.ToString()?.ToLowerInvariant()}",
		Mood.Alone when input.Activity is ActivityCategory.Away or ActivityCategory.Locked => "The desktop is away or locked and no recent motion was detected",
		Mood.Alone => "The desktop is offline and no recent motion was detected",
		Mood.Bored when input.Activity is ActivityCategory.Away or ActivityCategory.Locked => "The desktop is away or locked and there was recent motion",
		Mood.Bored => "The desktop has been offline for a while",
		_ => "No active concerns need your attention"
	};
}
