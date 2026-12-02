using System.Collections.Concurrent;
using System.Text.Json;
using CortanaKernel.Domain.Settings;
using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Notifications;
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

	private readonly Fabric _fabric;
	private readonly WarningStore _warnings;
	private readonly WarningState _warningState;
	private readonly AutomationEngine _automation;
	private readonly SettingsStore _settings;
	private readonly ActivityRegistry _activity;
	private readonly Lazy<CortanaKernel.Application.SnapshotService> _snapshots;

	public PushService(
		Fabric fabric,
		WarningStore warnings,
		WarningState warningState,
		AutomationEngine automation,
		SettingsStore settings,
		ActivityRegistry activity,
		Lazy<CortanaKernel.Application.SnapshotService> snapshots)
	{
		_fabric = fabric;
		_warnings = warnings;
		_warningState = warningState;
		_automation = automation;
		_settings = settings;
		_activity = activity;
		_snapshots = snapshots;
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

	/// Mood · devices that are on · warnings that are firing · the readings worth a glance
	public async Task<AndroidStatus> AndroidStatus(CancellationToken token)
	{
		bool enabled = _settings.Flag(SettingKey.NotificationsEnabled) && _settings.Flag(SettingKey.NotifyAndroid);
		if (!enabled) return new(false, "", DateTimeOffset.UtcNow);

		MoodStatus mood = await _snapshots.Value.CurrentMood(token);
		MoodConcern? concern = mood.Mood == Mood.Worried ? mood.Concerns.FirstOrDefault(entry => !entry.Acknowledged) : null;
		return new(true, StatusLine(mood.Label), DateTimeOffset.UtcNow, concern);
	}

	public async Task<string> StatusLine() => StatusLine((await _snapshots.Value.CurrentMood()).Label);

	private string StatusLine(string mood)
	{
		var parts = new List<string> { mood };
		AutomationView automation = _automation.View();
		if (automation.Status == AutomationStatus.Off) parts.Add("Auto off");
		else if (automation.HoldingUntil.HasValue) parts.Add("Auto held");

		try
		{
			var devices = "";
			foreach (VirtualDevice device in _fabric.RegisteredDevices.Where(device => device.InStatus))
				if (_fabric.IsOn(device.Id)) devices += device.IconOn;

			if (_activity.Current?.Playing is { Paused: false }) devices += "♪";
			if (devices.Length > 0) parts.Add(devices);

			var alerts = "";
			foreach (Warning warning in _warnings.All().Where(warning => warning is { Enabled: true, InStatus: true }))
				if (_warningState.IsActive(warning.Id)) alerts += warning.Icon;

			if (automation.SleepMode) alerts += "💤";
			if (alerts.Length > 0) parts.Add(alerts);

			var readings = "";
			foreach (SensorView sensor in _fabric.Sensors())
			{
				if (!sensor.Available || _fabric.Sensor(sensor.Sensor) is not { InStatus: true }) continue;

				readings += sensor.Kind == ReadingKind.Boolean
					? $" {sensor.Icon}"
					: $" {sensor.Value}{sensor.Unit}";
			}

			if (readings.Length > 0) parts.Add(readings.Trim());
		}
		catch (Exception ex)
		{
			Log.Error("Push", $"The status line failed: {ex.Message}");
		}

		return string.Join(" · ", parts);
	}

	public Task<WebPushReport> ShowMessage(NotificationEntry entry, bool test = false)
	{
		bool Wants(PushDeviceRequest device) => test ||
			((!device.AlertsOnly || entry.Level != NotificationLevel.Info) &&
			 (device.Sources is not { Count: > 0 } sources || sources.Contains(entry.Source.ToString())));

		return Deliver(entry.Message, Wants);
	}

	private async Task<WebPushReport> Deliver(string message, Func<PushDeviceRequest, bool> wants)
	{
		if (!_settings.Flag(SettingKey.NotificationsEnabled) || !_settings.Flag(SettingKey.NotifyWeb)
			|| _devices.IsEmpty || string.IsNullOrWhiteSpace(_keys.PrivateKey)) return new WebPushReport(0, 0);

		var details = new VapidDetails(Subject, _keys.PublicKey, _keys.PrivateKey);
		var stale = new List<PushDeviceRequest>();
		int attempted = 0;
		int accepted = 0;

		foreach (PushDeviceRequest device in _devices.Values)
		{
			if (!wants(device)) continue;
			attempted++;

			bool vibrate = device.Vibrate;

			var payload = new Dictionary<string, object?>
			{
				["title"] = "Cortana",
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
					JsonSerializer.Serialize(payload), details);
				accepted++;
			}
			catch (WebPushException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
			{
				stale.Add(device);
			}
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
		push.Value.ShowMessage(entry);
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
