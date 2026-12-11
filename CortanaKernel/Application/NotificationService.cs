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

	public void Raise(NotificationSource source, string message, NotificationLevel level = NotificationLevel.Info, string? reason = null, string? type = null)
	{
		Log.Write(NotificationSettings.Label(source), message);
		Result<string> result = Publish(new NotificationEntry(DateTimeOffset.UtcNow, source, level, message, reason, Type: type));
		if (!result.IsOk) Log.Error("Notifications", result.Error);
	}

	/// Explicit send, used by schedules and by the API, targeting one channel or all of them
	public Result<string> Send(NotifyRequest request)
	{
		if (string.IsNullOrWhiteSpace(request.Message)) return Result.Fail<string>("Nothing to send");
		if (request.Message.Length > 2000 || request.Type?.Length > 120 || request.Type is { } type && type.Any(char.IsControl))
			return Result.Fail<string>("Use a type of up to 120 characters and a message of up to 2,000 characters");
		if (!Enum.IsDefined(request.Source) || !Enum.IsDefined(request.Level) || request.Channel is { } channel && !Enum.IsDefined(channel))
			return Result.Fail<string>("Unknown notification source, level, or destination");
		return Publish(new NotificationEntry(DateTimeOffset.UtcNow, request.Source, request.Level, request.Message.Trim(),
			Type: string.IsNullOrWhiteSpace(request.Type) ? null : request.Type.Trim(), Target: request.Channel));
	}

	private Result<string> Publish(NotificationEntry pending)
	{
		NotificationEntry normalized = pending with { Message = Capitalize(pending.Message) };
		Result<NotificationEntry> saved = log.Add(normalized);
		if (!saved.IsOk) return Result.Fail<string>(saved.Error);
		NotificationEntry entry = saved.Value;
		bus.Publish(new NotificationRaised(entry, entry.Timestamp));

		var targets = _sinks.Where(sink => (entry.Target == null || entry.Target == sink.Channel) && Wants(sink.Channel, entry.Source)).ToList();
		if (targets.Count == 0) return Result.Ok("Saved to inbox");

		foreach (INotificationSink sink in targets) _ = Deliver(sink, entry);

		return Result.Ok("Sent");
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

	public IReadOnlyList<NotificationEntry> Recent(int limit, NotificationChannel? channel = null) => channel is { } destination
		? [.. log.Recent().Where(entry => (entry.Target is null || entry.Target == destination) && Wants(destination, entry.Source))
			.Take(Math.Clamp(limit, 1, 300))]
		: log.Recent(limit);

	public NotificationEntry? Find(string id, string version) => log.Find(id, version);

	public bool Dismiss(string id, string version) => Changed(log.Dismiss(id, version));

	public bool Clear() => Changed(log.Clear());

	private bool Changed(bool saved)
	{
		if (saved) bus.Publish(new NotificationInboxChanged(DateTimeOffset.UtcNow));
		return saved;
	}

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
