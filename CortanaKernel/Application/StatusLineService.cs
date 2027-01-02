using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

/// Builds the shared compact house status line and Android status payload independently of Web Push
public sealed class StatusLineService(
	SettingsStore settings,
	ActivityRegistry activity,
	IComputerEndpoint desktop,
	Fabric fabric,
	AutomationEngine automation,
	WarningStore warnings,
	WarningState warningState,
	KernelModules? modules = null,
	NotificationLog? inbox = null,
	NotificationService? notifications = null)
{
	public AndroidStatus ReadAndroidStatus()
	{
		bool enabled = notifications?.ChannelEnabled(NotificationChannel.Android) ?? DeliveryEnabled;
		string? inboxVersion = inbox is null
			? null
			: $"{inbox.Version}:{notifications?.RoutingFingerprint(NotificationChannel.Android) ?? ""}";
		bool quiet = notifications?.IsChannelQuiet(NotificationChannel.Android) ?? false;
		return new(enabled, enabled ? StatusLine() : "", DateTimeOffset.UtcNow, inboxVersion, quiet);
	}

	public string? ActiveWarningText()
	{
		Warning? active = warnings.All()
			.Where(warning => warning.Enabled && warningState.IsActive(warning.Id))
			.OrderByDescending(warning => warning.Level)
			.FirstOrDefault();
		return active?.Message;
	}

	public string StatusLine()
	{
		bool connected = desktop.Connected;
		DesktopActivity? current = connected ? activity.Current : null;
		var parts = new List<string> { DesktopActivityLabel(connected, current) };

		AutomationView auto = modules?.IsEnabled(ModuleIds.Automation) == false ? AutomationService.DisabledView : automation.View();
		SensorView[] readings = [.. fabric.Sensors(inStatusOnly: true).Where(sensor => sensor.Available)];
		string devices = string.Concat(fabric.RegisteredDevices
			.Where(device => device.InStatus && fabric.IsOn(device.Id))
			.Select(device => EntityIcons.ToPlainText(device.IconOn)));
		if (current?.Playing is { Paused: false }) devices += "♪";
		if (auto.SleepMode) devices += "💤";
		if (devices.Length > 0) parts.Add(devices);

		string sensors = string.Concat(readings.Where(sensor => sensor.Kind == ReadingKind.Boolean)
			.Select(sensor => EntityIcons.ToPlainText(sensor.Icon)));
		if (sensors.Length > 0) parts.Add(sensors);

		string alerts = string.Concat(warnings.All()
			.Where(warning => warning is { Enabled: true, InStatus: true } && warningState.IsActive(warning.Id))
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

	private bool DeliveryEnabled => modules?.IsEnabled(ModuleIds.Notifications) ?? settings.Flag(SettingKey.NotificationsEnabled);
}
