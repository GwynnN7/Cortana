using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Services;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public sealed record UserDeviceActionPerformed(string Device, SwitchAction Action, CommandOrigin Origin, DateTimeOffset At) : IDomainEvent;

/// The one place device commands are executed
public sealed class DeviceService(
	Fabric devices,
	AutomationEngine automation,
	IEnumerable<IChannelWriter> writers,
	IComputerEndpoint computer,
	IHostMachine host,
	SettingsStore settings,
	NotificationService notifications,
	ActivityRegistry activity,
	IEventBus bus,
	KernelModules? modules = null)
{
	private readonly Lock _switchGate = new();
	private VirtualDevice? _pendingPowerOff;
	private CancellationTokenSource? _shutdown;
	private Task? _shutdownWork;

	public IReadOnlyList<DeviceView> All() => devices.Devices(automation.OverrideUntil);

	public PowerState State(string device) => devices.State(device);

	public DeviceView? Describe(string device) =>
		devices.Device(device) is { } registered
			? All().FirstOrDefault(view => view.Device.Equals(registered.Id, StringComparison.OrdinalIgnoreCase))
			: null;

	public bool Known(string device) => devices.Device(device) is not null;

	/// The id behind whatever the caller said, so the rest of the pipeline only ever sees ids
	public string Resolve(string device) => devices.Device(device)?.Id ?? device;

	/// The desktop, as the registrations declare it rather than by a fixed name
	public DeviceView? Machine => devices.Machine is { } machine ? Describe(machine.Id) : null;

	private IChannelWriter? Writer(ChannelRef channel) =>
		writers.FirstOrDefault(writer => writer.Handles(channel.Source) && writer.Controls(channel.Channel));

	public Result<string> Switch(string wanted, SwitchAction action, CommandOrigin origin)
	{
		using KernelModules.Lease? lease = AcquireFabric();
		if (modules is not null && lease is null) return FabricUnavailable();

		string device = Resolve(wanted);
		SwitchAction resolved = devices.Resolve(device, action);

		Result<string> result = device switch
		{
			_ when device.Equals(devices.Machine?.Id, StringComparison.OrdinalIgnoreCase) => SwitchComputer(resolved),
			_ when device.Equals(Supply, StringComparison.OrdinalIgnoreCase) => SwitchPower(resolved, origin),
			_ => Apply(device, resolved == SwitchAction.On ? PowerState.On : PowerState.Off, origin)
		};

		if (result.IsOk && origin.IsUser)
			bus.Publish(new UserDeviceActionPerformed(device, resolved, origin, DateTimeOffset.Now));

		return result;
	}

	/// Shortcuts address an ID and use an explicit state. Pulses are edge-triggered.
	public Result<string> SetDesiredState(string id, SwitchAction action, CommandOrigin origin)
	{
		lock (_switchGate)
		{
			if (action is not (SwitchAction.On or SwitchAction.Off))
				return Result.Fail<string>("Choose On or Off");

			VirtualDevice? device = devices.RegisteredDevices.FirstOrDefault(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
			if (device is null) return Result.Fail<string>($"Registration '{id}' was removed");
			if (device.Pulse || device.Id.Equals(devices.Machine?.Id, StringComparison.OrdinalIgnoreCase))
				return Result.Fail<string>("This registration is unavailable to desired-state shortcuts");

			return Switch(device.Id, action, origin);
		}
	}

	public Result<string> ApplyAutomatic(string device, PowerState state, string reason)
	{
		using KernelModules.Lease? lease = AcquireFabric();
		return modules is not null && lease is null ? FabricUnavailable()
			: Apply(device, state, CommandOrigin.Automation with { Reason = reason });
	}

	private KernelModules.Lease? AcquireFabric() => modules?.TryAcquire(ModuleIds.Fabric);
	private static Result<string> FabricUnavailable() => Result.Fail<string>("Fabric is off");

	/// An output cannot be read back, so a restart writes the last known state onto the hardware again
	public void Restore()
	{
		if (devices.RegistrationIssue is { } registrations)
		{
			Log.Error("Devices", registrations);
			return;
		}

		if (devices.ChannelIssue is { } channels)
		{
			Log.Error("Devices", channels);
			return;
		}

		foreach ((string key, PowerState state) in devices.Written)
		{
			string[] parts = key.Split('/');
			if (parts.Length != 2) continue;

			var channel = new ChannelRef(parts[0], parts[1]);
			if (Writer(channel) is not { } writer) continue;
			if (state == PowerState.Off && ProtectsSupply([channel])) continue;

			Result<string> restored = writer.Apply(channel.Channel, state, false);
			if (restored.IsOk)
				Log.Write("Devices", $"Restored {key} to {state.ToString().ToLowerInvariant()}");
			else
			{
				devices.ReconcileChannels([], state, [channel]);
				Log.Error("Devices", $"Could not restore {key}: {restored.Error}");
			}
		}
	}

	private Result<string> Apply(string device, PowerState state, CommandOrigin origin, bool manualPowerOff = false)
	{
		lock (_switchGate)
		{
			if (devices.RegistrationIssue is { } issue) return Result.Fail<string>(issue);
			if (devices.ChannelIssue is { } channelIssue) return Result.Fail<string>(channelIssue);
			if (devices.Device(device) is not { } registered) return Result.Fail<string>($"'{device}' is not registered");

			if (state == PowerState.On && _pendingPowerOff is { } pending && Overlaps(registered, pending))
				CancelShutdown();

			if ((state == PowerState.Off || registered.Pulse) && ProtectsSupply(registered.Channels))
			{
				if (Supply is null)
					return Result.Fail<string>("Confirm the computer's supply in Hardware before switching this output");
				if (registered.Pulse)
					return Result.Fail<string>("A pulse cannot share the computer's supply");
				if (!manualPowerOff)
					return Result.Fail<string>("Use Power Off directly to cut the computer's supply");
				if (_shutdown is null && !computer.Connected)
					return Result.Fail<string>("The desktop agent is disconnected. Its supply has been left on");

				return QueuePowerOff(registered, origin);
			}

			return Write(registered, state, origin);
		}
	}

	private bool ProtectsSupply(IReadOnlyList<ChannelRef> channels)
	{
		VirtualDevice? machine = devices.Machine;
		if (machine?.IndependentPower == true) return false;

		if (Supply is { } supply && devices.Device(supply) is { } feed)
			return Overlaps(channels, feed.Channels);

		// The shipped Power registration is a candidate, not an assignment.
		// With no candidate to narrow the affected outputs, require a repair before any cutoff.
		return devices.Device(DeviceIds.Power) is not { } candidate || Overlaps(channels, candidate.Channels);
	}

	private bool Overlaps(VirtualDevice first, VirtualDevice second) => Overlaps(first.Channels, second.Channels);

	private bool Overlaps(IReadOnlyList<ChannelRef> first, IReadOnlyList<ChannelRef> second)
	{
		HashSet<string> channels = first.SelectMany(Linked).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
		return second.SelectMany(Linked).Select(Key).Any(channels.Contains);
	}

	private static string Key(ChannelRef channel) => $"{channel.Source}/{channel.Channel}";

	private IEnumerable<ChannelRef> Linked(ChannelRef channel) =>
		(Writer(channel)?.Linked(channel.Channel) ?? [channel.Channel]).Select(linked => channel with { Channel = linked });

	private Result<string> Write(VirtualDevice registered, PowerState state, CommandOrigin origin)
	{
		var confirmed = new List<ChannelRef>();
		var uncertain = new List<ChannelRef>();
		var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		string? failure = null;

		foreach (ChannelRef channel in registered.Channels)
		{
			if (!visited.Add(Key(channel))) continue;
			IChannelWriter? writer = Writer(channel);
			if (writer is null)
			{
				failure = $"No writer for {Key(channel)}";
				uncertain.Add(channel);
				break;
			}

			ChannelRef[] linked = [.. Linked(channel)];
			visited.UnionWith(linked.Select(Key));
			Result<string> written = writer.Apply(channel.Channel, state, registered.Pulse);
			if (!written.IsOk)
			{
				failure = $"{Key(channel)}: {written.Error}";
				uncertain.AddRange(linked);
				break;
			}

			confirmed.AddRange(linked);
		}

		PowerState finalState = registered.Pulse ? PowerState.Off : state;
		var (changed, saved) = devices.ReconcileChannels(confirmed, finalState, uncertain);
		foreach ((string touched, PowerState now) in changed)
			bus.Publish(new DeviceStateChanged(touched, now, origin, DateTimeOffset.Now));

		if (confirmed.Count > 0)
			Log.Write("Devices", $"{registered.Name} {(registered.Pulse ? "pulsed" : state.ToString().ToLowerInvariant())} " +
				$"({string.Join(", ", confirmed.Select(Key))}) by {origin.Actor} via {origin.Surface}" +
				$"{(origin.Reason.Length > 0 ? $": {origin.Reason}" : "")}");

		if (!saved) failure = $"{failure}{(failure is null ? "" : ". ")}Could not save the confirmed output states";
		if (failure is not null)
		{
			string detail = confirmed.Count == 0 ? failure : $"{failure}. Confirmed: {string.Join(", ", confirmed.Select(Key))}";
			return Result.Fail<string>(detail);
		}
		return Result.Ok(registered.Pulse ? "pulsed" : state.ToString());
	}

	/// The device that feeds the computer, as its registration declares it
	private string? Supply => devices.Machine is { IndependentPower: false, PoweredBy: { } id }
		&& devices.RegisteredDevices.FirstOrDefault(device => device.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { Pulse: false } feed
		&& !feed.Channels.Any(channel => channel.Source.Equals(SourceIds.Computer, StringComparison.OrdinalIgnoreCase))
		? feed.Id : null;

	private Result<string> SwitchComputer(SwitchAction action)
	{
		if (action == SwitchAction.On)
		{
			lock (_switchGate) CancelShutdown();
			if (Supply is { } supplied && devices.State(supplied) == PowerState.Off)
			{
				Result<string> supply = Apply(supplied, PowerState.On, CommandOrigin.Internal);
				if (!supply.IsOk) return supply;
			}

			if (computer.Connected) return Result.Ok("The computer is already on");

			Result<string> wake = computer.WakeOnLan();
			return wake.IsOk ? Result.Ok("Waking the computer") : wake;
		}

		if (!computer.Connected) return Result.Fail<string>("The desktop agent is disconnected. Its OS power state is unknown");

		// Shutdown returns when the command has been sent, before the OS can exit.
		return computer.Send(ComputerCommand.Shutdown, "").GetAwaiter().GetResult();
	}

	private Result<string> SwitchPower(SwitchAction action, CommandOrigin origin)
	{
		if (action == SwitchAction.On) return SwitchComputer(SwitchAction.On);

		if (Supply is not { } supply) return Result.Fail<string>("The computer declares no supply to cut");
		return Apply(supply, PowerState.Off, origin, manualPowerOff: origin.IsUser && !origin.ViaAi);
	}

	/// Called under the switch lock. A second request shares the pending shutdown.
	private Result<string> QueuePowerOff(VirtualDevice feed, CommandOrigin origin)
	{
		if (_shutdown is not null) return Result.Ok($"Shutdown already pending for {feed.Name}");

		var shutdown = new CancellationTokenSource();
		VirtualDevice? machine = devices.Machine;
		TimeSpan grace = settings.Seconds(SettingKey.ComputerShutdownGraceSeconds);
		_pendingPowerOff = feed;
		_shutdown = shutdown;
		_shutdownWork = Task.Run(async () =>
		{
			try
			{
				long generation = await computer.ShutDownAndWaitForDisconnect(grace, shutdown.Token);

				lock (_switchGate)
				{
					if (shutdown.IsCancellationRequested || !ReferenceEquals(_shutdown, shutdown)) return;
					using KernelModules.Lease? lease = AcquireFabric();
					if (modules is not null && lease is null) return;
					if (devices.Machine != machine || devices.Device(feed.Id) != feed)
						throw new InvalidOperationException("Registrations changed during shutdown. The supply has been left on");

					if (!computer.TryCutAfterDisconnect(generation, () =>
					{
						Result<string> result = Write(feed, PowerState.Off, origin);
						if (!result.IsOk) throw new InvalidOperationException(result.Error);
					}))
						throw new InvalidOperationException("The desktop reconnected. Its supply has been left on");

					_shutdown = null;
					_pendingPowerOff = null;
				}

				notifications.Raise(NotificationSource.Computer, $"{feed.Name} switched off",
					reason: $"The desktop stayed disconnected for {grace.TotalSeconds:0} seconds after the shutdown request",
					type: "desktop-supply-shutdown");
			}
			catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
			{
				// A later On request keeps the supply on.
			}
			catch (Exception ex)
			{
				Log.Error("Devices", $"The shutdown sequence failed: {ex.Message}");
				notifications.Raise(NotificationSource.Computer, $"Could not finish switching {feed.Name} off",
					NotificationLevel.Warning, ex.Message, type: "desktop-supply-shutdown");
			}
			finally
			{
				lock (_switchGate)
				{
					if (ReferenceEquals(_shutdown, shutdown))
					{
						_shutdown = null;
						_pendingPowerOff = null;
					}
				}
				shutdown.Dispose();
			}
		});

		return Result.Ok($"Shutdown requested. {feed.Name} will switch off after {grace.TotalSeconds:0} seconds disconnected");
	}

	private void CancelShutdown()
	{
		_shutdown?.Cancel();
		_shutdown = null;
		_pendingPowerOff = null;
	}

	internal Task CancelPendingShutdown()
	{
		lock (_switchGate)
		{
			CancelShutdown();
			return _shutdownWork ?? Task.CompletedTask;
		}
	}

	// ---------- the desktop machine ----------

	public bool ComputerConnected => computer.Connected;

	public async Task<Result<string>> CommandComputer(ComputerCommand command, string argument, CommandOrigin origin, CancellationToken token = default)
	{
		using KernelModules.Lease? lease = AcquireFabric();
		if (modules is not null && lease is null) return FabricUnavailable();
		using var operation = lease is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
		token = operation?.Token ?? token;

		if (ActivityRules.DoNotDisturb(activity.Current))
		{
			if (command == ComputerCommand.Remind) return Result.Fail<string>("Reminder held back while the desktop is busy");
			if (command == ComputerCommand.Notify && !origin.IsUser) return Result.Ok("Held back, the desktop is busy");
		}

		if (command is ComputerCommand.Reboot or ComputerCommand.Suspend or ComputerCommand.BootIntoOtherOperatingSystem)
			lock (_switchGate) CancelShutdown();

		Result<string> result = await computer.Send(command, argument, token);

		if (result.IsOk && origin.IsUser)
			bus.Publish(new UserDeviceActionPerformed(devices.Machine?.Id ?? DeviceIds.Computer, SwitchAction.Toggle, origin, DateTimeOffset.Now));

		return result;
	}

	// ---------- the Raspberry ----------

	public async Task<Result<string>> CommandRaspberry(RaspberryCommand command, string argument, CancellationToken token = default)
	{
		using KernelModules.Lease? lease = AcquireFabric();
		if (modules is not null && lease is null) return FabricUnavailable();
		using var operation = lease is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
		return command switch
		{
			RaspberryCommand.Shutdown => host.PowerOff(),
			RaspberryCommand.Reboot => host.Reboot(),
			RaspberryCommand.RunShellCommand => await host.RunShellCommand(argument, operation?.Token ?? token),
			_ => Result.Fail<string>($"Unknown command '{command}'")
		};
	}

	public async Task<IReadOnlyList<RaspberryInfoView>> HostInformation(CancellationToken token = default) =>
	[
		new(RaspberryInfo.Temperature, Units.Number(host.CpuTemperature), Units.For(RaspberryInfo.Temperature)),
		new(RaspberryInfo.Location, host.Location.ToString(), ""),
		new(RaspberryInfo.Gateway, host.Gateway, ""),
		new(RaspberryInfo.PublicIp, await host.PublicIpAddress(token), "")
	];

	public async Task<Result<string>> HostInformation(RaspberryInfo info, CancellationToken token = default) => info switch
	{
		RaspberryInfo.Temperature => Result.Ok(Units.Number(host.CpuTemperature)),
		RaspberryInfo.Location => Result.Ok(host.Location.ToString()),
		RaspberryInfo.Gateway => Result.Ok(host.Gateway),
		RaspberryInfo.PublicIp => Result.Ok(await host.PublicIpAddress(token)),
		_ => Result.Fail<string>($"Unknown property '{info}'")
	};
}
