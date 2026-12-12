namespace CortanaLib.Contracts;

public enum ActivityCategory
{
	Idle,
	Browsing,
	Coding,
	Gaming,
	Media,
	Away,
	Locked,
	Studying
}

public enum ActivityDetail
{
	CategoryOnly,
	GameTitles,
	NowPlaying
}

public sealed record NowPlaying(
	string? Artist,
	string? Title,
	string? Album,
	bool Paused);

public sealed record DesktopActivity(
	ActivityCategory Category,
	string? Subject,
	ActivityDetail Detail,
	DateTimeOffset Since,
	int IdleSeconds,
	bool Locked,
	bool Fullscreen,
	NowPlaying? Playing = null,
	/// A game has the focus. Unlike Category this stays true while the player is idle on a controller
	bool Gaming = false);
