using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public sealed class SensorService(
	Fabric fabric,
	WarningState state,
	WarningStore warnings,
	SettingsStore flags,
	NotificationService notifications,
	IEventBus bus,
	KernelModules? modules = null,
	Lazy<DeviceService>? devices = null)
{
	public IReadOnlyList<SensorView> All() => fabric.Sensors();

	public IReadOnlyList<SourceView> Sources() => fabric.Views();

	public void Describe(string source, IReadOnlyDictionary<string, string> facts) => fabric.Describe(source, facts);

	public SourceView? Source(string source) =>
		fabric.Views().FirstOrDefault(view => view.Id.Equals(source, StringComparison.OrdinalIgnoreCase));

	public Result<string> Read(string sensor)
	{
		SensorView? view = View(sensor);

		if (view is null) return Result.Fail<string>($"Unknown sensor '{sensor}'");
		return view.Available ? Result.Ok(view.Value) : Result.Fail<string>($"{view.Name} has no reading");
	}

	private SensorView? View(string sensor) =>
		fabric.Sensor(sensor) is { } registered
			? fabric.Sensors().FirstOrDefault(entry => entry.Sensor.Equals(registered.Id, StringComparison.OrdinalIgnoreCase))
			: null;

	public string Describe(string sensor)
	{
		SensorView? view = View(sensor);
		if (view is not { Available: true }) return $"{sensor} is unavailable";

		return fabric.Sensor(sensor)?.Kind == ReadingKind.Boolean
			? view.Value == "true" ? $"{view.Name} detected" : $"No {view.Name.ToLowerInvariant()}"
			: $"{view.Value}{view.Unit}";
	}

	public void Observe(string source, IReadOnlyDictionary<string, double> values, DateTimeOffset at)
	{
		VirtualSensor[] registered = [.. fabric.Registered.Where(sensor => sensor.Source.Equals(source, StringComparison.OrdinalIgnoreCase))];
		var readings = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

		foreach ((string channel, double raw) in values)
		{
			VirtualSensor? sensor = registered.FirstOrDefault(entry => entry.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase));
			readings[channel] = sensor is { Offset: not 0 } ? Math.Round(raw + sensor.Offset, 2) : raw;
		}

		bool wasOnline = fabric.IsOnline(source);

		fabric.Observe(source, readings, at);

		if (!wasOnline) bus.Publish(new SensorAvailabilityChanged(true, at));

		bus.Publish(new SensorReadingReceived(at));
	}

	public void SourceConnected(string source) => ReportSourceAvailability(source, true);

	public void SourceDisconnected(string source)
	{
		fabric.Dropped(source);
		bus.Publish(new SensorAvailabilityChanged(false, DateTimeOffset.Now));
		ReportSourceAvailability(source, false);
	}

	private void ReportSourceAvailability(string source, bool online)
	{
		string name = SourceLabels.Name(source, fabric.Fact(source, "name"));
		string type = NotificationSettings.AvailabilityTypePrefix + source;
		string contextRef = $"source:{source}";
		if (online)
		{
			NotificationLevel onlineLevel = Enum.TryParse(flags.Read(SettingKey.HardwareOnlineLevel), true, out NotificationLevel parsed)
				? parsed : NotificationLevel.Info;
			if (onlineLevel >= NotificationLevel.Warning)
			{
				notifications.Resolve(NotificationSource.Sensors, type);
				notifications.Raise(NotificationSource.Sensors, $"{name} online", onlineLevel,
					$"{name} connected to Cortana", type: type, category: NotificationCategory.System, contextRef: contextRef);
			}
			else
			{
				notifications.Resolve(NotificationSource.Sensors, type, $"{name} online",
					$"{name} connected to Cortana", contextRef: contextRef);
			}
			return;
		}

		NotificationLevel offlineLevel = Enum.TryParse(flags.Read(SettingKey.HardwareOfflineLevel), true, out NotificationLevel parsedOffline)
			? parsedOffline : NotificationLevel.Warning;
		notifications.Raise(NotificationSource.Sensors, $"{name} offline", offlineLevel,
			$"{name} lost its connection to Cortana", type: type, category: NotificationCategory.System, contextRef: contextRef);
	}

	public void EvaluateWarnings(DateTimeOffset now)
	{
		if (!(modules?.IsEnabled(ModuleIds.Warnings) ?? flags.Flag(SettingKey.WarningsEnabled))) return;

		foreach (Warning warning in warnings.All())
		{
			if (!warning.Enabled) continue;

			bool active = state.IsActive(warning.Id);
			string contextRef = WarningContextRef(warning);

			if (active && state.Since(warning.Id) is { } since && now - since >= TimeSpan.FromMinutes(warning.CooldownMinutes))
			{
				state.Clear(warning.Id);
				notifications.Resolve(NotificationSource.Warnings, warning.Id);
				bus.Publish(new WarningStateChanged(warning.Id, false, now));
				continue;
			}

			if (!active && WarningRules.Fires(warning, fabric.Read))
			{
				state.Raise(warning.Id, now);
				string explanation = WarningRules.Explain(warning, fabric.Read, fabric.Sensor);
				notifications.Raise(NotificationSource.Warnings, warning.Message, warning.Level,
					explanation, type: warning.Id, category: NotificationCategory.Alert,
					contextRef: contextRef,
					expiresAt: warning.CooldownMinutes > 0 ? now.AddMinutes(warning.CooldownMinutes) : null);
				bus.Publish(new WarningStateChanged(warning.Id, true, now));
				if (warning.OnFire is { } onFire) RunWarningAction(warning, onFire, explanation);
				continue;
			}

			if (active && WarningRules.Clears(warning, fabric.Read))
			{
				state.Clear(warning.Id);
				string explanation = WarningRules.Explain(warning, fabric.Read, fabric.Sensor);
				notifications.Resolve(NotificationSource.Warnings, warning.Id,
					$"{warning.Name} back to normal", reason: explanation, contextRef: contextRef);
				bus.Publish(new WarningStateChanged(warning.Id, false, now));
				if (warning.OnClear is { } onClear) RunWarningAction(warning, onClear, explanation);
			}
		}
	}

	private static string WarningContextRef(Warning warning) =>
		warning.Triggers.FirstOrDefault(trigger => !trigger.Sustains) is { } primary
			? $"sensor:{primary.Sensor}"
			: warning.Triggers.FirstOrDefault() is { } first
				? $"sensor:{first.Sensor}"
				: $"warning:{warning.Id}";

	private void RunWarningAction(Warning warning, ScheduleAction action, string reason)
	{
		if (devices is null) return;
		_ = Task.Run(async () =>
		{
			try
			{
				using KernelModules.Lease? lease = modules?.TryAcquire(ModuleIds.Warnings);
				if (modules is not null && (lease is null || lease.Token.IsCancellationRequested)) return;
				Result<string> result = await devices.Value.ExecuteAction(action,
					CommandOrigin.Automation with { Reason = $"{warning.Name}: {reason}" }, lease?.Token ?? default);
				if (!result.IsOk)
					notifications.Raise(NotificationSource.Warnings,
						$"{warning.Name}: {BindRules.DescribeAction(action)} failed",
						NotificationLevel.Warning, result.Error, type: $"warning-action:{warning.Id}",
						category: NotificationCategory.System, contextRef: WarningContextRef(warning));
			}
			catch (Exception ex)
			{
				CortanaLib.Runtime.Log.Error("Warnings", $"Action for '{warning.Name}' failed: {ex.Message}");
			}
		});
	}
}
