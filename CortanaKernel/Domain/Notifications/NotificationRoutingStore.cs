using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Notifications;

public interface INotificationRoutingRepository
{
	IReadOnlyList<ChannelRouteRule>? Load();
	bool Save(IReadOnlyList<ChannelRouteRule> rules);
}

/// Owns per-channel notification routing rules persisted in NotificationRouting.json.
public sealed class NotificationRoutingStore
{
	private static readonly NotificationCategory[] StandardCategories =
		[NotificationCategory.Alert, NotificationCategory.System, NotificationCategory.Message, NotificationCategory.Job];

	private static readonly NotificationCategory[] PushCategories =
		[NotificationCategory.Alert, NotificationCategory.Message, NotificationCategory.Job];

	private static readonly NotificationChannel[] ChannelOrder =
	[
		NotificationChannel.Kiosk,
		NotificationChannel.Desktop,
		NotificationChannel.Android,
		NotificationChannel.WebPush,
		NotificationChannel.Telegram,
		NotificationChannel.Discord
	];

	private readonly INotificationRoutingRepository? _repository;
	private readonly Lock _gate = new();
	private Dictionary<NotificationChannel, ChannelRouteRule> _rules;
	private string _version = Guid.NewGuid().ToString("N");

	public event Action<ChannelRouteRule>? Changed;

	public NotificationRoutingStore(INotificationRoutingRepository? repository = null)
	{
		_repository = repository;
		_rules = Initialise(repository);
	}

	public string Version { get { lock (_gate) return _version; } }

	public IReadOnlyList<ChannelRouteRule> All()
	{
		lock (_gate) return [.. ChannelOrder.Select(channel => _rules[channel])];
	}

	public ChannelRouteRule For(NotificationChannel channel)
	{
		lock (_gate) return _rules.TryGetValue(channel, out ChannelRouteRule? rule) ? rule : DefaultFor(channel);
	}

	public Result<ChannelRouteRule> Save(ChannelRouteRule requested)
	{
		if (!Enum.IsDefined(requested.Channel) || !Enum.IsDefined(requested.MinLevel))
			return Result.Fail<ChannelRouteRule>("Unknown channel or minimum severity level");

		NotificationCategory[] categories =
		[
			.. (requested.Categories ?? []).Where(Enum.IsDefined).Distinct()
		];
		ChannelRouteRule normalized = requested with { Categories = categories };

		lock (_gate)
		{
			var next = new Dictionary<NotificationChannel, ChannelRouteRule>(_rules) { [normalized.Channel] = normalized };
			IReadOnlyList<ChannelRouteRule> ordered = [.. ChannelOrder.Select(channel => next[channel])];
			if (_repository is not null && !_repository.Save(ordered))
				return Result.Fail<ChannelRouteRule>("Could not save notification routing");
			_rules = next;
			_version = Guid.NewGuid().ToString("N");
		}

		Changed?.Invoke(normalized);
		return Result.Ok(normalized);
	}

	private static Dictionary<NotificationChannel, ChannelRouteRule> Initialise(INotificationRoutingRepository? repository)
	{
		Dictionary<NotificationChannel, ChannelRouteRule> defaults =
			ChannelOrder.ToDictionary(channel => channel, DefaultFor);

		IReadOnlyList<ChannelRouteRule>? stored = repository?.Load();
		if (stored is null)
		{
			repository?.Save([.. ChannelOrder.Select(channel => defaults[channel])]);
			return defaults;
		}

		bool added = false;
		foreach (ChannelRouteRule rule in stored)
		{
			if (!Enum.IsDefined(rule.Channel)) continue;
			NotificationCategory[] categories = [.. (rule.Categories ?? []).Where(Enum.IsDefined).Distinct()];
			defaults[rule.Channel] = rule with
			{
				MinLevel = Enum.IsDefined(rule.MinLevel) ? rule.MinLevel : NotificationLevel.Warning,
				Categories = categories
			};
		}

		foreach (NotificationChannel channel in ChannelOrder)
			if (!stored.Any(rule => rule.Channel == channel)) added = true;

		if (added) repository?.Save([.. ChannelOrder.Select(channel => defaults[channel])]);
		return defaults;
	}

	public static ChannelRouteRule DefaultFor(NotificationChannel channel) => channel switch
	{
		NotificationChannel.Kiosk => new(channel, true, NotificationLevel.Info, StandardCategories,
			RespectSleep: true, RespectDesktopDnd: false, QuietWhenAtDesk: false),
		NotificationChannel.Desktop => new(channel, true, NotificationLevel.Warning, StandardCategories,
			RespectSleep: true, RespectDesktopDnd: true, QuietWhenAtDesk: false),
		NotificationChannel.Android => new(channel, true, NotificationLevel.Warning, StandardCategories,
			RespectSleep: true, RespectDesktopDnd: false, QuietWhenAtDesk: true),
		NotificationChannel.WebPush => new(channel, false, NotificationLevel.Critical, PushCategories,
			RespectSleep: true, RespectDesktopDnd: false, QuietWhenAtDesk: false),
		NotificationChannel.Telegram => new(channel, false, NotificationLevel.Warning, StandardCategories,
			RespectSleep: false, RespectDesktopDnd: false, QuietWhenAtDesk: false),
		NotificationChannel.Discord => new(channel, false, NotificationLevel.Warning, StandardCategories,
			RespectSleep: false, RespectDesktopDnd: false, QuietWhenAtDesk: false),
		_ => new(channel, false, NotificationLevel.Warning, StandardCategories)
	};
}
