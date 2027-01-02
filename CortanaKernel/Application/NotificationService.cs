using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public sealed class NotificationService
{
	private readonly NotificationLog _log;
	private readonly IReadOnlyList<INotificationSink> _sinks;
	private readonly SettingsStore _settings;
	private readonly IEventBus _bus;
	private readonly KernelModules? _modules;
	private readonly NotificationRoutingStore _routing;
	private readonly ActivityRegistry? _activity;
	private readonly IComputerEndpoint? _computer;
	private readonly Lazy<AutomationService>? _automation;

	public NotificationService(
		NotificationLog log,
		IEnumerable<INotificationSink> sinks,
		SettingsStore settings,
		IEventBus bus,
		KernelModules? modules = null,
		NotificationRoutingStore? routing = null,
		ActivityRegistry? activity = null,
		IComputerEndpoint? computer = null,
		Lazy<AutomationService>? automation = null)
	{
		_log = log;
		_sinks = [.. sinks];
		_settings = settings;
		_bus = bus;
		_modules = modules;
		_routing = routing ?? new NotificationRoutingStore();
		_activity = activity;
		_computer = computer;
		_automation = automation;
		_routing.Changed += _ => _bus.Publish(new NotificationInboxChanged(DateTimeOffset.UtcNow));
	}

	public IReadOnlyList<ChannelRouteRule> Routing() => _routing.All();

	public ChannelRouteRule RouteFor(NotificationChannel channel) => _routing.For(channel);

	public Result<ChannelRouteRule> SaveRoute(ChannelRouteRule rule) => _routing.Save(rule);

	public void Raise(
		NotificationSource source,
		string message,
		NotificationLevel level = NotificationLevel.Info,
		string? reason = null,
		string? type = null,
		NotificationCategory? category = null,
		string? contextRef = null,
		DateTimeOffset? expiresAt = null)
	{
		Log.Write(NotificationSettings.Label(source), message);
		NotificationCategory effective = category ?? NotificationSettings.DefaultCategory(source, level);
		Result<string> result = Publish(new NotificationEntry(
			DateTimeOffset.UtcNow, source, level, message, reason,
			Type: type, Category: effective, ContextRef: contextRef, ExpiresAt: expiresAt));
		if (!result.IsOk) Log.Error("Notifications", result.Error);
	}

	/// Marks a stateful Inbox entry as resolved and optionally logs the recovery event to the Activity feed.
	public void Resolve(
		NotificationSource source,
		string type,
		string? recoveryMessage = null,
		string? reason = null,
		string? contextRef = null)
	{
		DateTimeOffset now = DateTimeOffset.UtcNow;
		NotificationEntry? resolved = _log.Resolve(source, type, now);
		if (resolved is not null) _bus.Publish(new NotificationInboxChanged(now));

		if (!string.IsNullOrWhiteSpace(recoveryMessage))
		{
			string message = Capitalize(recoveryMessage);
			Log.Write(NotificationSettings.Label(source), message);
			NotificationEntry activity = _log.AddActivity(new NotificationEntry(
				now, source, NotificationLevel.Info, message, reason,
				Type: type, Category: NotificationCategory.Activity, ContextRef: contextRef));
			_bus.Publish(new NotificationRaised(activity, now));
			DeliverToTargets(activity);
		}
	}

	/// Explicit send, used by schedules, AI, CLI publish, and the API, targeting one channel or all enabled ones
	public Result<string> Send(NotifyRequest request)
	{
		if (string.IsNullOrWhiteSpace(request.Message)) return Result.Fail<string>("Nothing to send");
		if (request.Message.Length > 2000 || request.Type?.Length > 120 || request.Type is { } type && type.Any(char.IsControl))
			return Result.Fail<string>("Use a type of up to 120 characters and a message of up to 2,000 characters");
		if (!Enum.IsDefined(request.Source) || !Enum.IsDefined(request.Level)
			|| request.Channel is { } channel && !Enum.IsDefined(channel)
			|| request.Category is { } cat && !Enum.IsDefined(cat))
			return Result.Fail<string>("Unknown notification source, level, category, or destination");

		string trimmed = request.Message.Trim();
		Log.Write(NotificationSettings.Label(request.Source), trimmed);
		NotificationCategory category = request.Category ?? NotificationSettings.DefaultCategory(request.Source, request.Level);
		return Publish(new NotificationEntry(
			DateTimeOffset.UtcNow, request.Source, request.Level, trimmed,
			Reason: string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
			Type: string.IsNullOrWhiteSpace(request.Type) ? null : request.Type.Trim(),
			Target: request.Channel,
			Category: category,
			ExpiresAt: request.ExpiresAt,
			ContextRef: string.IsNullOrWhiteSpace(request.ContextRef) ? null : request.ContextRef.Trim()));
	}

	private Result<string> Publish(NotificationEntry pending)
	{
		NotificationCategory category = pending.Category ?? NotificationSettings.DefaultCategory(pending.Source, pending.Level);
		NotificationEntry normalized = pending with { Message = Capitalize(pending.Message), Category = category };

		// Routine Activity Info telemetry goes to the Activity feed instead of cluttering the actionable Inbox.
		if (category == NotificationCategory.Activity && normalized.Level == NotificationLevel.Info)
		{
			NotificationEntry activity = _log.AddActivity(normalized);
			_bus.Publish(new NotificationRaised(activity, activity.Timestamp));
			int sent = DeliverToTargets(activity);
			return Result.Ok(sent > 0 ? "Sent" : "Logged to activity");
		}

		Result<NotificationEntry> saved = _log.Add(normalized);
		if (!saved.IsOk) return Result.Fail<string>(saved.Error);
		NotificationEntry entry = saved.Value;
		_bus.Publish(new NotificationRaised(entry, entry.Timestamp));

		int delivered = DeliverToTargets(entry);
		return Result.Ok(delivered > 0 ? "Sent" : "Saved to inbox");
	}

	private int DeliverToTargets(NotificationEntry entry)
	{
		var delivered = 0;
		foreach (INotificationSink sink in _sinks)
		{
			if (!Matches(sink.Channel, entry)) continue;
			if (ShouldHoldBack(sink.Channel, entry)) continue;
			bool silent = IsSilentFor(sink.Channel, entry);
			_ = Deliver(sink, entry, silent);
			delivered++;
		}
		return delivered;
	}

	private static string Capitalize(string message)
	{
		string trimmed = message.Trim();
		if (trimmed.Length == 0 || !char.IsLower(trimmed[0])) return trimmed;
		if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
			|| trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
			return trimmed;
		return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
	}

	public IReadOnlyList<NotificationEntry> Recent(int limit, NotificationChannel? channel = null, bool activeOnly = false) =>
		channel is { } destination
			? [.. _log.Recent(activeOnly: activeOnly)
				.Where(entry => Matches(destination, entry))
				.Take(Math.Clamp(limit, 1, 300))]
			: _log.Recent(limit, activeOnly);

	public IReadOnlyList<NotificationEntry> RecentSince(DateTimeOffset since, NotificationChannel channel) =>
		[.. _log.Recent()
			.Where(entry => entry.Timestamp > since && Matches(channel, entry))
			.OrderBy(entry => entry.Timestamp)];

	public IReadOnlyList<NotificationEntry> Activity(int limit = 100) => _log.RecentActivity(limit);

	public int UnreadCount => _log.UnreadCount;

	public string Version => _log.Version;

	public NotificationEntry? Find(string id, string version) => _log.Find(id, version);

	public bool MarkRead(string id, string version) => Changed(_log.MarkRead(id, version, DateTimeOffset.UtcNow));

	public bool MarkAllRead() => Changed(_log.MarkAllRead(DateTimeOffset.UtcNow));

	public bool Dismiss(string id, string version) => Changed(_log.Dismiss(id, version));

	public bool Clear() => Changed(_log.Clear());

	private bool Changed(bool saved)
	{
		if (saved) _bus.Publish(new NotificationInboxChanged(DateTimeOffset.UtcNow));
		return saved;
	}

	public bool DeliveryEnabled => _modules?.IsEnabled(ModuleIds.Notifications) ?? _settings.Flag(SettingKey.NotificationsEnabled);

	public bool ChannelEnabled(NotificationChannel channel) => DeliveryEnabled && _routing.For(channel).Enabled;

	public bool IsChannelQuiet(NotificationChannel channel)
	{
		ChannelRouteRule rule = _routing.For(channel);
		if (rule.RespectSleep && IsSleepMode()) return true;
		if (rule.QuietWhenAtDesk && IsAtDesk()) return true;
		return false;
	}

	public string RoutingFingerprint(NotificationChannel channel) => _routing.Version;

	private bool Matches(NotificationChannel channel, NotificationEntry entry)
	{
		if (!DeliveryEnabled) return false;
		if (entry.Target is { } target && target != channel) return false;

		ChannelRouteRule rule = _routing.For(channel);
		if (!rule.Enabled) return false;

		// An explicitly targeted notification honors the destination's Enabled gate without category/min-level suppression.
		if (entry.Target == channel) return true;

		if (entry.Level < rule.MinLevel) return false;
		return rule.Categories.Contains(entry.EffectiveCategory);
	}

	private bool ShouldHoldBack(NotificationChannel channel, NotificationEntry entry)
	{
		if (entry.Level >= NotificationLevel.Critical) return false;
		ChannelRouteRule rule = _routing.For(channel);
		return rule.RespectDesktopDnd && ActivityRules.DoNotDisturb(_activity?.Current);
	}

	private bool IsSilentFor(NotificationChannel channel, NotificationEntry entry)
	{
		if (entry.Level >= NotificationLevel.Critical) return false;
		return IsChannelQuiet(channel);
	}

	private bool IsSleepMode() => _automation?.Value.View().SleepMode ?? false;

	private bool IsAtDesk() => ActivityRules.AtDesk(_computer?.Connected ?? false, _activity?.Current);

	private async Task Deliver(INotificationSink sink, NotificationEntry entry, bool silent)
	{
		using KernelModules.Lease? lease = _modules?.TryAcquire(ModuleIds.Notifications);
		if (_modules is not null && lease is null) return;
		try
		{
			await sink.Deliver(entry, silent, lease?.Token ?? default);
		}
		catch (OperationCanceledException) when (lease is { Token.IsCancellationRequested: true }) { }
		catch (Exception ex)
		{
			Log.Error("Notifications", $"{sink.Channel} delivery failed: {ex.Message}");
		}
	}
}
