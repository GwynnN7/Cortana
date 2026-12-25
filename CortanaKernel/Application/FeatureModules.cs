using CortanaKernel.Infrastructure.Gpio;
using CortanaKernel.Infrastructure.Raspberry;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Services;
using CortanaKernel.Domain.Settings;
using CortanaKernel.Infrastructure.Ai;
using CortanaKernel.Infrastructure.Network;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

internal static class ModuleIds
{
	public const string Fabric = "fabric";
	public const string Automation = "automation";
	public const string Warnings = "warnings";
	public const string History = "history";
	public const string Volition = "volition";
	public const string Memory = "memory";
	public const string Notes = "notes";
	public const string Notifications = "notifications";
	public const string Schedules = "schedules";

	// These settings supplied the original on/off preference before Modules.json existed.
	public static readonly IReadOnlyDictionary<SettingKey, string> FormerSwitches = new Dictionary<SettingKey, string>
	{
		[SettingKey.WarningsEnabled] = Warnings,
		[SettingKey.VolitionEnabled] = Volition,
		[SettingKey.MemoryEnabled] = Memory,
		[SettingKey.NotesEnabled] = Notes,
		[SettingKey.NotificationsEnabled] = Notifications
	};
}

internal static class FeatureModules
{
	public static void AddFeatureModules(this IServiceCollection services)
	{
		// Resolve workers as they start. Some workers call other modules through KernelModules.
		services.AddSingleton<IKernelModule, FabricModule>();
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.Notifications, "Notifications", "Delivers alerts to enabled clients",
			provider.GetRequiredService<SettingsStore>().Flag(SettingKey.NotificationsEnabled)));
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.Memory, "Memory", "Stores and recalls personal context",
			provider.GetRequiredService<SettingsStore>().Flag(SettingKey.MemoryEnabled), token => provider.GetRequiredService<MemoryMaintenance>().Run(token)));
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.Notes, "Notes", "Stores notes and tasks",
			provider.GetRequiredService<SettingsStore>().Flag(SettingKey.NotesEnabled)));
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.Warnings, "Warnings", "Evaluates sensor thresholds",
			provider.GetRequiredService<SettingsStore>().Flag(SettingKey.WarningsEnabled), token => provider.GetRequiredService<WarningMonitor>().Run(token),
			dependencies: [ModuleIds.Fabric]));
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.Automation, "Automation", "Evaluates binds and manages sleep",
			true, token => provider.GetRequiredService<AutomationService>().Run(token),
			() => provider.GetRequiredService<AutomationService>().Reset(), [ModuleIds.Fabric]));
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.History, "History", "Records readings and builds summaries",
			true, token => provider.GetRequiredService<HistoryService>().Run(token), dependencies: [ModuleIds.Fabric]));
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.Volition, "Volition", "Sends unsolicited messages",
			provider.GetRequiredService<SettingsStore>().Flag(SettingKey.VolitionEnabled), token => provider.GetRequiredService<VolitionService>().Run(token),
			dependencies: [AiModule.Key]));
		services.AddSingleton<IKernelModule>(provider => new FeatureModule(ModuleIds.Schedules, "Schedules", "Runs calendar and event-triggered actions",
			true, token => provider.GetRequiredService<ScheduleService>().Run(token)));
	}

	public static IReadOnlyList<PluginView> Views(this KernelModules modules) =>
		[.. modules.All().Select(module => new PluginView(module.Id, module.Name, module.Purpose,
			module.State == ModuleState.Enabled, true, module.Detail))];

	private sealed class FeatureModule(string id, string name, string purpose, bool enabledByDefault,
		Func<CancellationToken, Task>? run = null, Action? reset = null, IReadOnlyList<string>? dependencies = null) : IKernelModule
	{
		private Task? _worker;
		public string Id => id;
		public string Name => name;
		public string Purpose => purpose;
		public bool EnabledByDefault => enabledByDefault;
		public IReadOnlyList<string> Dependencies => dependencies ?? [];
		public Task? Completion => _worker;

		public Task StartAsync(CancellationToken lifetime)
		{
			_worker = run?.Invoke(lifetime);
			return _worker is { IsCompleted: true } ? _worker : Task.CompletedTask;
		}

		public async Task StopAsync()
		{
			Task? worker = _worker;
			_worker = null;
			try
			{
				if (worker is not null) await worker;
			}
			catch (OperationCanceledException) { }
			finally { reset?.Invoke(); }
		}
	}

	private sealed class FabricModule(IServiceProvider services) : IKernelModule
	{
		private readonly List<Task> _workers = [];
		private CancellationTokenSource? _listenerStop;
		private bool _restored;

		public string Id => ModuleIds.Fabric;
		public string Name => "Fabric";
		public string Purpose => "Connects hardware and owns sensor and device registrations";
		public bool EnabledByDefault => true;
		public Task? Completion
		{
			get
			{
				Task[] workers = [.. _workers.Where(worker => !worker.IsCompletedSuccessfully)];
				return workers.Length == 0 ? null : Task.WhenAny(workers).Unwrap();
			}
		}

		public Task StartAsync(CancellationToken lifetime)
		{
			Fabric fabric = services.GetRequiredService<Fabric>();
			fabric.Seed(FabricDefaults.Sources, FabricDefaults.Registered);
			SourceDescriptor pi = FabricDefaults.Sources.Single(source => source.Id == SourceIds.Raspberry);
			RaspberryDisplayWriter display = services.GetRequiredService<RaspberryDisplayWriter>();
			RaspberryLedWriter leds = services.GetRequiredService<RaspberryLedWriter>();
			string[] piOutputs = [.. services.GetRequiredService<GpioDeviceController>().Channels,
				.. (display.Available ? [RaspberryDisplayWriter.Channel] : Array.Empty<string>()),
				.. leds.Channels];
			fabric.Announce(pi with { Outputs = piOutputs });
			if (display.Available && services.GetRequiredService<IHostMachine>().DisplayBrightness is { } brightness)
			{
				display.Remember(brightness);
				fabric.ReconcileChannels([new ChannelRef(SourceIds.Raspberry, RaspberryDisplayWriter.Channel)],
					brightness > 0 ? PowerState.On : PowerState.Off, []);
			}
			foreach (string led in leds.Channels)
				if (leds.ReadState(led) is { } ledState)
					fabric.ReconcileChannels([new ChannelRef(SourceIds.Raspberry, led)], ledState, []);
			// Keep the hardware connection alive during module drain so an active pulse can release its output.
			_listenerStop = new CancellationTokenSource();
			_workers.Add(services.GetRequiredService<ConnectionServer>().Listen(_listenerStop.Token));
			foreach (SourceDescriptor source in fabric.Sources.Where(source => source.Kind == SourceKind.Host))
				fabric.Touch(source.Id);
			if (!_restored)
			{
				services.GetRequiredService<DeviceService>().Restore();
				_restored = true;
			}
			_workers.Add(services.GetRequiredService<MetricsService>().Run(lifetime));
			_workers.Add(services.GetRequiredService<DeviceService>().RecoverPulseReleases(lifetime));
			return Task.CompletedTask;
		}

		public async Task StopAsync()
		{
			try
			{
				if (_restored) await services.GetRequiredService<DeviceService>().CancelPendingOff();
				_listenerStop?.Cancel();
				await Task.WhenAll(_workers);
			}
			catch (OperationCanceledException) { }
			finally
			{
				_listenerStop?.Dispose();
				_listenerStop = null;
				_workers.Clear();
				services.GetRequiredService<Fabric>().ClearLiveReadings();
				services.GetRequiredService<IEventBus>().Publish(new SensorAvailabilityChanged(false, DateTimeOffset.Now));
			}
		}
	}
}
