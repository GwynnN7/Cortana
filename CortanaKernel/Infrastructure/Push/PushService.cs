using System.Collections.Concurrent;
using System.Text.Json;
using CortanaKernel.Application;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;
using WebPush;

namespace CortanaKernel.Infrastructure.Push;

/// VAPID Web Push subscription storage and per-notification browser delivery
public sealed class PushService
{
	private const string Subject = "mailto:cortana@localhost";

	private static readonly string KeyPath = CortanaEnvironment.Path_(CortanaFolder.Config, "CortanaKernel/Vapid.json");
	private static readonly string DevicePath = CortanaEnvironment.Path_(CortanaFolder.Config, "CortanaKernel/PushDevices.json");

	private readonly WebPushClient _client = new();
	private readonly ConcurrentDictionary<string, PushDeviceRequest> _devices = new();
	private readonly Lock _deviceGate = new();
	private readonly Vapid _keys;

	private readonly SettingsStore _settings;
	private readonly KernelModules? _modules;
	private readonly StatusLineService? _statusLine;

	public PushService(SettingsStore settings, KernelModules? modules = null, StatusLineService? statusLine = null)
	{
		_settings = settings;
		_modules = modules;
		_statusLine = statusLine;
		_keys = LoadKeys();

		foreach (PushDeviceRequest device in JsonStore.Read<List<PushDeviceRequest>>(DevicePath) ?? [])
			_devices[device.Endpoint] = device;
	}

	public string PublicKey => _keys.PublicKey;

	public int DeviceCount => _devices.Count;

	public string StatusLine() => _statusLine?.StatusLine() ?? "";

	public Result<string> Subscribe(PushDeviceRequest device)
	{
		if (string.IsNullOrWhiteSpace(device.Endpoint)) return Result.Fail<string>("Missing endpoint");

		bool known;
		lock (_deviceGate)
		{
			known = _devices.ContainsKey(device.Endpoint);
			List<PushDeviceRequest> next = [.. _devices.Values.Where(entry => entry.Endpoint != device.Endpoint), device];
			if (!Save(next)) return Result.Fail<string>("Could not save the browser subscription");
			_devices[device.Endpoint] = device;
		}

		return Result.Ok(known ? "This browser was already registered" : "Browser registered");
	}

	public Result<string> Unsubscribe(string endpoint)
	{
		lock (_deviceGate)
		{
			if (!_devices.ContainsKey(endpoint)) return Result.Fail<string>("That browser is not registered");
			if (!Save([.. _devices.Values.Where(entry => entry.Endpoint != endpoint)]))
				return Result.Fail<string>("Could not remove the browser subscription");
			_devices.TryRemove(endpoint, out _);
			return Result.Ok("Browser removed");
		}
	}

	public Task<WebPushReport> ShowMessage(NotificationEntry entry, bool silent = false, bool test = false, CancellationToken token = default)
	{
		bool Wants(PushDeviceRequest device) => test ||
			((!device.AlertsOnly || entry.Level != NotificationLevel.Info) &&
			 (device.Sources is not { Count: > 0 } sources || sources.Contains(entry.Source.ToString())));

		string title = entry.Source == NotificationSource.Sensors
			? NotificationSettings.Label(entry.Source)
			: entry.EffectiveCategory == NotificationCategory.Message
				? "Cortana"
				: $"Cortana · {entry.EffectiveCategory}";
		string tag = entry.Id is { Length: > 0 } id ? $"cortana:{id}" : "cortana-message";
		return Deliver(title, entry.Message, tag, silent, Wants, token);
	}

	private bool DeliveryEnabled => _modules?.IsEnabled(ModuleIds.Notifications) ?? _settings.Flag(SettingKey.NotificationsEnabled);

	private async Task<WebPushReport> Deliver(string title, string message, string tag, bool forceSilent, Func<PushDeviceRequest, bool> wants, CancellationToken token)
	{
		if (!DeliveryEnabled || _devices.IsEmpty || string.IsNullOrWhiteSpace(_keys.PrivateKey))
			return new WebPushReport(0, 0);

		var details = new VapidDetails(Subject, _keys.PublicKey, _keys.PrivateKey);
		var stale = new List<PushDeviceRequest>();
		int attempted = 0;
		int accepted = 0;

		foreach (PushDeviceRequest device in _devices.Values)
		{
			token.ThrowIfCancellationRequested();
			if (!wants(device)) continue;
			attempted++;

			bool vibrate = !forceSilent && device.Vibrate;

			var payload = new Dictionary<string, object?>
			{
				["title"] = title,
				["body"] = message,
				["tag"] = tag,
				["silent"] = !vibrate,
				["ongoing"] = false,
				["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
				["url"] = "/logs"
			};

			if (vibrate) payload["vibrate"] = new[] { 60 };

			try
			{
				await _client.SendNotificationAsync(
					new PushSubscription(device.Endpoint, device.P256dh, device.Auth),
					JsonSerializer.Serialize(payload), details, token);
				accepted++;
			}
			catch (WebPushException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
			{
				stale.Add(device);
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
			catch (Exception ex)
			{
				Log.Error("Push", $"Send failed: {ex.Message}");
			}
		}

		if (stale.Count > 0)
		{
			lock (_deviceGate)
			{
				string[] expired =
				[
					.. stale.Where(device => ReferenceEquals(_devices.GetValueOrDefault(device.Endpoint), device))
						.Select(device => device.Endpoint)
				];
				if (expired.Length > 0 && Save([.. _devices.Values.Where(device => !expired.Contains(device.Endpoint))]))
				{
					foreach (string endpoint in expired) _devices.TryRemove(endpoint, out _);
					Log.Write("Push", $"Dropped {expired.Length} expired browser(s)");
				}
			}
		}

		return new WebPushReport(attempted, accepted);
	}

	private static bool Save(IReadOnlyList<PushDeviceRequest> devices) => JsonStore.Write(DevicePath, devices);

	private sealed record Vapid(string PublicKey, string PrivateKey)
	{
		public Vapid() : this("", "") { }
	}

	private static Vapid LoadKeys()
	{
		Result<Vapid?> stored = JsonStore.ReadResult<Vapid>(KeyPath);
		if (stored.IsOk && stored.Value is { PublicKey.Length: > 0, PrivateKey.Length: > 0 } keysOnDisk) return keysOnDisk;
		if (!stored.IsOk || stored.Value is not null)
		{
			Log.Error("Push", "VAPID keys are unreadable. Repair Vapid.json and restart the Kernel");
			return new Vapid();
		}

		VapidDetails generated = VapidHelper.GenerateVapidKeys();
		var keys = new Vapid(generated.PublicKey, generated.PrivateKey);

		if (!JsonStore.Write(KeyPath, keys)) return new Vapid();
		Log.Write("Push", "Generated a new VAPID key pair");
		return keys;
	}
}

/// Sends filtered alerts to subscribed browsers
public sealed class WebPushSink(Lazy<PushService> push) : INotificationSink
{
	public NotificationChannel Channel => NotificationChannel.WebPush;

	public Task Deliver(NotificationEntry entry, bool silent = false, CancellationToken token = default) =>
		push.Value.ShowMessage(entry, silent: silent, token: token);
}

/// Delivery to external clients on the private event stream
public sealed class StreamNotificationSink(NotificationChannel channel, StateBroadcaster broadcaster) : INotificationSink
{
	public NotificationChannel Channel { get; } = channel;

	public Task Deliver(NotificationEntry entry, bool silent = false, CancellationToken token = default)
	{
		broadcaster.Push(Channel, entry, silent);
		return Task.CompletedTask;
	}
}
