using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public sealed class NotificationService(
	NotificationLog log,
	IEnumerable<INotificationSink> sinks,
	SettingsStore settings,
	IEventBus bus,
	KernelModules? modules = null)
{
	private readonly IReadOnlyList<INotificationSink> _sinks = [.. sinks];

	public void Raise(NotificationSource source, string message, NotificationLevel level = NotificationLevel.Info, string? reason = null)
	{
		var entry = new NotificationEntry(DateTimeOffset.Now, source, level, message, reason);

		log.Add(entry);
		Log.Write(source.ToString(), message);
		bus.Publish(new NotificationRaised(entry, entry.Timestamp));

		foreach (INotificationSink sink in _sinks.Where(sink => Wants(sink.Channel, entry.Source)))
			_ = Deliver(sink, entry);
	}

	/// Explicit send, used by schedules and by the API, targeting one channel or all of them
	public Result<string> Send(NotifyRequest request)
	{
		if (string.IsNullOrWhiteSpace(request.Message)) return Result.Fail<string>("Nothing to send");

		var entry = new NotificationEntry(DateTimeOffset.Now, request.Source, request.Level, request.Message);
		log.Add(entry);
		bus.Publish(new NotificationRaised(entry, entry.Timestamp));

		var targets = _sinks.Where(sink => (request.Channel == null || request.Channel == sink.Channel) && Wants(sink.Channel, entry.Source)).ToList();
		if (targets.Count == 0) return Result.Ok("Logged without delivery");

		foreach (INotificationSink sink in targets) _ = Deliver(sink, entry);

		return Result.Ok("Sent");
	}

	public IReadOnlyList<NotificationEntry> Recent(int limit) => log.Recent(limit);

	public void Clear() => log.Clear();

	public bool DeliveryEnabled => modules?.IsEnabled(ModuleIds.Notifications) ?? settings.Flag(SettingKey.NotificationsEnabled);

	private bool Wants(NotificationChannel channel, NotificationSource source) =>
		DeliveryEnabled
		&& NotificationSettings.Sources.TryGetValue(source, out SettingKey key) && settings.Flag(key)
		&& channel switch
	{
		NotificationChannel.Web => settings.Flag(SettingKey.NotifyWeb),
		NotificationChannel.Telegram => settings.Flag(SettingKey.NotifyTelegram),
		NotificationChannel.Discord => settings.Flag(SettingKey.NotifyDiscord),
		NotificationChannel.Android => settings.Flag(SettingKey.NotifyAndroid),
		_ => false
	};

	private async Task Deliver(INotificationSink sink, NotificationEntry entry)
	{
		using KernelModules.Lease? lease = modules?.TryAcquire(ModuleIds.Notifications);
		if (modules is not null && lease is null) return;
		try
		{
			await sink.Deliver(entry, lease?.Token ?? default);
		}
		catch (OperationCanceledException) when (lease is { Token.IsCancellationRequested: true }) { }
		catch (Exception ex)
		{
			Log.Error("Notifications", $"{sink.Channel} delivery failed: {ex.Message}");
		}
	}
}
