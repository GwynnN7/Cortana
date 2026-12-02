using System.Collections.Concurrent;
using System.Text.Json;
using CortanaKernel.Domain.Ai;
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

/// The browser status notification
public sealed class PushService : BackgroundService
{
	private const string StatusTag = "cortana-status";
	private const string MessageTag = "cortana-message";
	private const string Subject = "mailto:cortana@localhost";

	private static readonly TimeSpan Safeguard = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(300);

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
	private readonly AiSettingsStore _aiSettings;
	private readonly ActivityRegistry _activity;
	private readonly Lazy<CortanaKernel.Application.SnapshotService> _snapshots;
	private readonly IEventBus _bus;

	private readonly SemaphoreSlim _pending = new(0, 1);
	private DateTimeOffset _overlayUntil = DateTimeOffset.MinValue;
	private readonly Lock _statusGate = new();
	private readonly SemaphoreSlim _refreshGate = new(1, 1);
	private string _lastStatus = "";
	private DateTimeOffset OverlayUntil { get { lock (_statusGate) return _overlayUntil; } }

	public PushService(
		Fabric fabric,
		WarningStore warnings,
		WarningState warningState,
		AutomationEngine automation,
		AiSettingsStore aiSettings,
		ActivityRegistry activity,
		Lazy<CortanaKernel.Application.SnapshotService> snapshots,
		IEventBus bus)
	{
		_fabric = fabric;
		_warnings = warnings;
		_warningState = warningState;
		_automation = automation;
		_aiSettings = aiSettings;
		_activity = activity;
		_snapshots = snapshots;
		_bus = bus;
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

		_ = RefreshStatus(force: true);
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
	public async Task<string> StatusLine()
	{
		var parts = new List<string> { (await _snapshots.Value.Mood()).ToString() };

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

			if (_automation.View().SleepMode) alerts += "💤";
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

	private const int MaxOverlayLength = 80;

	/// The overlay replaces a one-line status, so anything long is trimmed
	private static string Shorten(string message)
	{
		string single = message.ReplaceLineEndings(" ").Trim();
		return single.Length <= MaxOverlayLength ? single : string.Concat(single.AsSpan(0, MaxOverlayLength - 1), "…");
	}

	public async Task RefreshStatus(bool force = false)
	{
		await _refreshGate.WaitAsync();
		try
		{
			lock (_statusGate)
			{
				if (DateTimeOffset.Now < _overlayUntil) return;
				// An overlay changed the phone's notification even if the house itself did not change.
				force |= _overlayUntil != DateTimeOffset.MinValue;
				_overlayUntil = DateTimeOffset.MinValue;
			}

			string line = await StatusLine();
			if (!force && line == _lastStatus) return;
			// A failed attempt must remain eligible for retry on the next event or safeguard.
			WebPushReport report = await Deliver("", line, device => device.StatusNotification, StatusTag, _ => false, "/");
			if (report.Accepted > 0 && report.Accepted == report.Attempted)
				_lastStatus = line;
			else _lastStatus = "";
		}
		catch (Exception ex)
		{
			_lastStatus = "";
			Log.Error("Push", $"Could not refresh status: {ex.Message}");
		}
		finally
		{
			_refreshGate.Release();
		}
	}

	public Task<WebPushReport> ShowMessage(NotificationEntry entry)
	{
		bool Wants(PushDeviceRequest device) =>
			device.StatusNotification &&
			(!device.AlertsOnly || entry.Level != NotificationLevel.Info) &&
			(device.Sources is not { Count: > 0 } sources || sources.Contains(entry.Source.ToString()));

		return Deliver("Cortana", entry.Message, Wants, MessageTag, device => device.Vibrate, "/logs");
	}

	/// An accepted event replaces the status body for a configured moment, then the newest status is rebuilt from live state
	public async Task ShowEvent(NotificationEntry entry)
	{
		bool Wants(PushDeviceRequest device) =>
			device.StatusNotification &&
			(!device.AlertsOnly || entry.Level != NotificationLevel.Info) &&
			(device.Sources is not { Count: > 0 } sources || sources.Contains(entry.Source.ToString()));

		if (!_devices.Values.Any(Wants))
		{
			await RefreshStatus();
			return;
		}

		await _refreshGate.WaitAsync();
		try
		{
			await Deliver("", Shorten(entry.Message), Wants, StatusTag, device => device.Vibrate, "/logs");
			_lastStatus = "";
			var hold = TimeSpan.FromSeconds(Math.Clamp(_aiSettings.Number(AiSettingKey.PushEventSeconds), 1, 120));
			lock (_statusGate) _overlayUntil = DateTimeOffset.Now + hold;
		}
		finally
		{
			_refreshGate.Release();
		}
		Signal();
	}

	// ---------- lifecycle ----------

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		using IDisposable subscription = _bus.SubscribeAll(_ => Signal());

		await RefreshStatus();
		DateTimeOffset nextRefresh = DateTimeOffset.Now + Safeguard;

		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				DateTimeOffset now = DateTimeOffset.Now;
				DateTimeOffset overlay = OverlayUntil;
				DateTimeOffset due = overlay > now ? overlay : nextRefresh;
				await _pending.WaitAsync(due > now ? due - now : TimeSpan.Zero, stoppingToken);
				await Task.Delay(Coalesce, stoppingToken);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			if (DateTimeOffset.Now < OverlayUntil) continue;

			// A deadline, not an idle timeout: a busy sensor stream must not postpone the safeguard.
			bool force = DateTimeOffset.Now >= nextRefresh;
			await RefreshStatus(force);
			if (force) nextRefresh = DateTimeOffset.Now + Safeguard;
		}
	}

	private void Signal()
	{
		try { _pending.Release(); }
		catch (SemaphoreFullException) { /* already queued */ }
	}

	// ---------- delivery ----------

	private async Task<WebPushReport> Deliver(string title, string body, Func<PushDeviceRequest, bool> wants, string? tag, Func<PushDeviceRequest, bool> vibrates, string url)
	{
		if (_devices.IsEmpty || string.IsNullOrWhiteSpace(_keys.PrivateKey)) return new WebPushReport(0, 0);

		var details = new VapidDetails(Subject, _keys.PublicKey, _keys.PrivateKey);
		var stale = new List<PushDeviceRequest>();
		int attempted = 0;
		int accepted = 0;

		foreach (PushDeviceRequest device in _devices.Values)
		{
			if (!wants(device)) continue;
			attempted++;

			bool vibrate = vibrates(device);

			var payload = new Dictionary<string, object?>
			{
				["title"] = title,
				["body"] = body,
				["tag"] = tag,
				["silent"] = !vibrate,
				["ongoing"] = tag != null,
				["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
				["url"] = url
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

/// Bridges the notification domain to the browser status notification
public sealed class WebPushSink(Lazy<PushService> push) : INotificationSink
{
	public NotificationChannel Channel => NotificationChannel.Web;

	public Task Deliver(NotificationEntry entry, CancellationToken token = default) =>
		entry.Source == NotificationSource.Cortana ? push.Value.ShowMessage(entry) : push.Value.ShowEvent(entry);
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
