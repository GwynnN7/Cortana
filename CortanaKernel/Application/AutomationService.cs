using System.Collections.Concurrent;
using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

public sealed class AutomationWorld(Fabric fabric, WarningState warnings, BindStore binds, IComputerEndpoint computer) : IAutomationWorld
{
	public PowerState DeviceState(string device) => fabric.State(device);

	public bool ComputerConnected => computer.Connected;

	public bool SourcesOnline => fabric.Sources.All(source => fabric.IsOnline(source.Id));

	/// The desktop can go offline during normal use without affecting critical source health.
	public bool CriticalSourcesOnline => fabric.Sources
		.Where(source => source.Kind != SourceKind.Computer)
		.All(source => fabric.IsOnline(source.Id));

	public bool WarningActive => warnings.Any;

	public IReadOnlyList<Composite> Composites => fabric.Composites;

	public Reading? Read(string sensor) => fabric.Read(sensor);

	public string DeviceName(string device) => fabric.Device(device)?.Name ?? device;

	public IReadOnlyList<Bind> Binds => binds.All();
}

public sealed class AutomationEffects(
	Lazy<DeviceService> devices,
	Fabric fabric,
	NotificationService notifications,
	IEventBus bus,
	KernelModules modules) : IAutomationEffects
{
	private readonly ConcurrentDictionary<string, byte> _switching = new(StringComparer.OrdinalIgnoreCase);
	private readonly Lock _actionGate = new();
	private Task _actionQueue = Task.CompletedTask;

	public void SwitchDevice(string device, PowerState state, string reason)
	{
		if (!_switching.TryAdd(device, 0)) return;
		_ = Task.Run(() =>
		{
			try
			{
				using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Automation);
				if (lease is null || lease.Token.IsCancellationRequested) return;
				Result<string> result = devices.Value.ApplyAutomatic(device, state, reason);
				string name = fabric.Device(device)?.Name ?? device;
				notifications.Raise(NotificationSource.Automation,
					result.IsOk ? $"{name}: {result.Value}" : $"Could not switch {name}",
					result.IsOk ? NotificationLevel.Info : NotificationLevel.Warning,
					result.IsOk ? reason : result.Error, type: $"device:{device}",
					category: result.IsOk ? NotificationCategory.Activity : NotificationCategory.System);
			}
			catch (Exception ex) { CortanaLib.Runtime.Log.Error("Automation", ex.Message); }
			finally { _switching.TryRemove(device, out _); }
		});
	}

	/// Command binds execute in strict FIFO order so two binds transitioning in the same pass never race
	public void RunAction(string bindName, ScheduleAction action, string reason)
	{
		lock (_actionGate)
			_actionQueue = _actionQueue.ContinueWith(
				_ => ExecuteActionAsync(bindName, action, reason),
				TaskScheduler.Default).Unwrap();
	}

	private async Task ExecuteActionAsync(string bindName, ScheduleAction action, string reason)
	{
		try
		{
			using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Automation);
			if (lease is null || lease.Token.IsCancellationRequested) return;
			Result<string> result = await devices.Value.ExecuteAction(action,
				CommandOrigin.Automation with { Reason = reason }, lease.Token);
			notifications.Raise(NotificationSource.Automation,
				result.IsOk ? $"{bindName}: {result.Value}" : $"{bindName}: {BindRules.DescribeAction(action)} failed",
				result.IsOk ? NotificationLevel.Info : NotificationLevel.Warning,
				result.IsOk ? reason : result.Error, type: $"bind:{bindName}",
				category: result.IsOk ? NotificationCategory.Activity : NotificationCategory.System);
		}
		catch (Exception ex) { CortanaLib.Runtime.Log.Error("Automation", ex.Message); }
	}

	public void Observe(string sensor, double value)
	{
		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Fabric);
		if (lease is not null) fabric.Observe(SourceIds.Kernel, new Dictionary<string, double> { [sensor] = value }, DateTimeOffset.Now);
	}

	public void Compute(string composite, double value)
	{
		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Fabric);
		if (lease is not null) fabric.Compute(composite, value, DateTimeOffset.Now);
	}

	public void TellComputer(string message) =>
		_ = devices.Value.CommandComputer(ComputerCommand.Notify, message, CommandOrigin.Automation);

	public void Notify(NotificationSource source, string message, string type, NotificationLevel level = NotificationLevel.Info, string? reason = null) =>
		notifications.Raise(source, message, level, reason, type,
			category: level >= NotificationLevel.Warning ? NotificationCategory.System : NotificationCategory.Activity);

	public void Publish(IDomainEvent domainEvent) => bus.Publish(domainEvent);
}

public sealed class AutomationService(
	AutomationEngine engine,
	SettingsStore settings,
	IEventBus bus,
	KernelModules modules,
	Fabric fabric)
{
	private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

	public AutomationEngine Engine => engine;

	public AutomationView View() => modules.IsEnabled(ModuleIds.Automation) ? engine.View() : DisabledView;

	internal static readonly AutomationView DisabledView = new(false, AutomationStatus.Off, TimeContext.Day,
		false, null, false, null, null, null, false, false, null, false, false, false);

	public void Reevaluate()
	{
		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Automation);
		if (lease is not null) engine.Evaluate();
	}

	public Result<string> SetSleepMode(SwitchAction action, CommandOrigin origin)
	{
		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Automation);
		return lease is null ? Unavailable() : engine.RequestSleepMode(action, origin);
	}

	/// Hands control back to automation immediately, without waiting for the hold to time out
	public Result<string> ReleaseHolds(CommandOrigin origin)
	{
		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Automation);
		if (lease is null) return Unavailable();
		if (engine.View().Status != AutomationStatus.Holding) return Result.Ok("Nothing is being held");

		engine.ReleaseHolds($"requested by {origin}");
		return Result.Ok("Automation resumed");
	}

	public Result<string> SetAutomation(SwitchAction action, CommandOrigin origin)
	{
		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Automation);
		if (lease is null) return Unavailable();
		bool target = action switch
		{
			SwitchAction.On => true,
			SwitchAction.Off => false,
			_ => !settings.Flag(SettingKey.AutomationEnabled)
		};

		Result<string> written = settings.Write(SettingKey.AutomationEnabled, target ? "On" : "Off");
		if (!written.IsOk) return written;

		bus.Publish(new AutomationEnabledChanged(target, origin, DateTimeOffset.Now));
		return Result.Ok(target ? "Automation on" : "Automation off");
	}

	private static Result<string> Unavailable() => Result.Fail<string>("Automation is off");

	internal void Reset()
	{
		engine.Reset();
		fabric.ClearDerivedReadings();
		bus.Publish(new CompositeReadingsChanged(DateTimeOffset.Now));
	}

	internal async Task Run(CancellationToken stoppingToken)
	{
		void Handle(Action operation)
		{
			using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Automation);
			if (lease is { Token.IsCancellationRequested: false }) operation();
		}
		using var readings = bus.Subscribe<SensorReadingReceived>(_ => Handle(engine.OnSensorReading));
		using var availability = bus.Subscribe<SensorAvailabilityChanged>(_ => Handle(engine.OnSensorReading));
		using var computers = bus.Subscribe<ComputerConnectionChanged>(fact =>
			Handle(fact.Connected ? engine.OnComputerConnected : engine.OnComputerDisconnected));
		using var devices = bus.Subscribe<UserDeviceActionPerformed>(fact => Handle(() => engine.OnUserDeviceAction(fact.Device)));
		using var commands = bus.Subscribe<UserCommandActionPerformed>(fact => Handle(() => engine.OnUserCommandAction(fact.Target)));
		using var enabled = bus.Subscribe<AutomationEnabledChanged>(fact => Handle(() => engine.OnAutomationChanged(fact.Enabled, fact.Origin)));
		using var settingsChanged = bus.Subscribe<SettingChanged>(fact => Handle(() => engine.OnSettingsChanged(fact.Setting)));
		engine.Start();

		using var timer = new PeriodicTimer(TickInterval);
		while (await timer.WaitForNextTickAsync(stoppingToken))
		{
			try
			{
				engine.Tick();
			}
			catch (Exception ex)
			{
				CortanaLib.Runtime.Log.Error("Automation", $"Tick failed: {ex.Message}");
			}
		}
	}

}
