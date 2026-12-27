using System.Collections.Concurrent;
using System.Text.Json;
using CortanaKernel.Application;
using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;
using WebPush;

namespace CortanaKernel.Infrastructure.Push;

/// Web Push alert delivery and the shared house status line
public sealed class PushService
{
	private const string MessageTag = "cortana-message";
	private const string Subject = "mailto:cortana@localhost";

	private static readonly string KeyPath = CortanaEnvironment.Path_(CortanaFolder.Config, "CortanaKernel/Vapid.json");
	private static readonly string DevicePath = CortanaEnvironment.Path_(CortanaFolder.Config, "CortanaKernel/PushDevices.json");

	private readonly WebPushClient _client = new();
	private readonly ConcurrentDictionary<string, PushDeviceRequest> _devices = new();
	private readonly Lock _deviceGate = new();
	private readonly Vapid _keys;

	private readonly SettingsStore _settings;
	private readonly ActivityRegistry _activity;
	private readonly IComputerEndpoint _desktop;
	private readonly Fabric _fabric;
	private readonly AutomationEngine _automation;
	private readonly WarningStore _warnings;
	private readonly WarningState _warningState;
	private readonly KernelModules? _modules;
	private readonly NotificationLog? _inbox;

	public PushService(SettingsStore settings, ActivityRegistry activity, IComputerEndpoint desktop,
		Fabric fabric, AutomationEngine automation, WarningStore warnings, WarningState warningState, KernelModules? modules = null,
		NotificationLog? inbox = null)
	{
		_settings = settings;
		_activity = activity;
		_desktop = desktop;
		_fabric = fabric;
		_automation = automation;
		_warnings = warnings;
		_warningState = warningState;
		_modules = modules;
		_inbox = inbox;
		_keys = LoadKeys();

		foreach (PushDeviceRequest device in JsonStore.Read<List<PushDeviceRequest>>(DevicePath) ?? [])
			_devices[device.Endpoint] = device;
	}

	public string PublicKey => _keys.PublicKey;

	public int DeviceCount => _devices.Count;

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

	// ---------- the status line ----------

	public AndroidStatus ReadAndroidStatus()
	{
		bool enabled = DeliveryEnabled && _settings.Flag(SettingKey.NotifyAndroid);
		string? inboxVersion = _inbox is null ? null : $"{_inbox.Version}:{string.Concat(
			NotificationSettings.Sources.Values.Select(key => _settings.Flag(key) ? '1' : '0'))}";
		return new(enabled, enabled ? StatusLine() : "", DateTimeOffset.UtcNow, inboxVersion);
	}

	public string StatusLine()
	{
		bool connected = _desktop.Connected;
		DesktopActivity? activity = connected ? _activity.Current : null;
		var parts = new List<string> { DesktopActivityLabel(connected, activity) };

		AutomationView automation = _modules?.IsEnabled(ModuleIds.Automation) == false ? AutomationService.DisabledView : _automation.View();
		SensorView[] readings = [.. _fabric.Sensors(inStatusOnly: true).Where(sensor => sensor.Available)];
		string devices = string.Concat(_fabric.RegisteredDevices
			.Where(device => device.InStatus && _fabric.IsOn(device.Id))
			.Select(device => EntityIcons.ToPlainText(device.IconOn)));
		if (activity?.Playing is { Paused: false }) devices += "♪";
		if (automation.SleepMode) devices += "💤";
		if (devices.Length > 0) parts.Add(devices);

		string sensors = string.Concat(readings.Where(sensor => sensor.Kind == ReadingKind.Boolean)
			.Select(sensor => EntityIcons.ToPlainText(sensor.Icon)));
		if (sensors.Length > 0) parts.Add(sensors);

		string alerts = string.Concat(_warnings.All()
			.Where(warning => warning is { Enabled: true, InStatus: true } && _warningState.IsActive(warning.Id))
			.Select(warning => EntityIcons.ToPlainText(warning.Icon)));
		if (alerts.Length > 0) parts.Add(alerts);

		if (readings.FirstOrDefault(sensor => sensor.Sensor == SensorIds.Temperature) is { } temperature)
			parts.Add(temperature.Value + temperature.Unit);

		return string.Join(" · ", parts);
	}

	internal static string DesktopActivityLabel(bool connected, DesktopActivity? activity) => (connected, activity) switch
	{
		(false, _) => "Home",
		(_, { Locked: true }) => nameof(ActivityCategory.Locked),
		(_, null) => nameof(ActivityCategory.Idle),
		(_, { Category: ActivityCategory.Media }) => "Watching",
		(_, { Category: var category }) => category.ToString()
	};

	public Task<WebPushReport> ShowMessage(NotificationEntry entry, bool test = false, CancellationToken token = default)
	{
		bool Wants(PushDeviceRequest device) => test ||
			((!device.AlertsOnly || entry.Level != NotificationLevel.Info) &&
			 (device.Sources is not { Count: > 0 } sources || sources.Contains(entry.Source.ToString())));

		string title = entry.Source == NotificationSource.Sensors ? NotificationSettings.Label(entry.Source) : "Cortana";
		return Deliver(title, entry.Message, Wants, token);
	}

	private bool DeliveryEnabled => _modules?.IsEnabled(ModuleIds.Notifications) ?? _settings.Flag(SettingKey.NotificationsEnabled);

	private async Task<WebPushReport> Deliver(string title, string message, Func<PushDeviceRequest, bool> wants, CancellationToken token)
	{
		if (!DeliveryEnabled || !_settings.Flag(SettingKey.NotifyWeb)
			|| _devices.IsEmpty || string.IsNullOrWhiteSpace(_keys.PrivateKey)) return new WebPushReport(0, 0);

		var details = new VapidDetails(Subject, _keys.PublicKey, _keys.PrivateKey);
		var stale = new List<PushDeviceRequest>();
		int attempted = 0;
		int accepted = 0;

		foreach (PushDeviceRequest device in _devices.Values)
		{
			token.ThrowIfCancellationRequested();
			if (!wants(device)) continue;
			attempted++;

			bool vibrate = device.Vibrate;

			var payload = new Dictionary<string, object?>
			{
				["title"] = title,
				["body"] = message,
				["tag"] = MessageTag,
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
	public NotificationChannel Channel => NotificationChannel.Web;

	public Task Deliver(NotificationEntry entry, CancellationToken token = default) =>
		push.Value.ShowMessage(entry, token: token);
}

/// Delivery to external clients on the private event stream
public sealed class StreamNotificationSink(NotificationChannel channel, CortanaKernel.Application.StateBroadcaster broadcaster) : INotificationSink
{
	public NotificationChannel Channel { get; } = channel;

	public Task Deliver(NotificationEntry entry, CancellationToken token = default)
	{
		broadcaster.Push(Channel, entry);
		return Task.CompletedTask;
	}
}
