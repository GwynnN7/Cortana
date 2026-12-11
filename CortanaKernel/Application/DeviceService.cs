using System.Collections.Concurrent;
using System.Diagnostics;
using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Services;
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
	NotificationService notifications,
	ActivityRegistry activity,
	IEventBus bus,
	KernelModules? modules = null)
{
	private sealed class PendingOff(HashSet<string> outputs)
	{
		public HashSet<string> Outputs { get; } = outputs;
		public CancellationTokenSource Cancel { get; } = new();
		public Task Work { get; set; } = Task.CompletedTask;
	}

	private sealed record OutputReceipt(string Device, Task<Result<string>> Completion, Func<bool>? IsCurrent, Func<bool> Reconcile);
	private sealed record PulseFeedback(VirtualDevice Device, DeviceView Before, DateTimeOffset Until);

	private readonly Lock _switchGate = new();
	private readonly List<PendingOff> _pending = [];
	private readonly Dictionary<string, DateTimeOffset> _lastPulse = new(StringComparer.OrdinalIgnoreCase);
	private static readonly TimeSpan PulseDebounce = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan PulseFeedbackTimeout = TimeSpan.FromSeconds(10);
	private readonly ConcurrentDictionary<string, PulseFeedback> _pulseFeedback = new(StringComparer.OrdinalIgnoreCase);

	public IReadOnlyList<DeviceView> All() => [.. devices.Devices(automation.OverrideUntil).Select(ShowPulseFeedback)];

	private DeviceView ShowPulseFeedback(DeviceView view)
	{
		if (!_pulseFeedback.TryGetValue(view.Device, out PulseFeedback? feedback)) return view;
		if (DateTimeOffset.UtcNow < feedback.Until && ReferenceEquals(devices.Device(view.Device), feedback.Device)
			&& view.State == feedback.Before.State && view.Uncertain == feedback.Before.Uncertain)
			return view with { PulsePending = true, StatusDetail = "Waiting for status feedback" };

		_pulseFeedback.TryRemove(new KeyValuePair<string, PulseFeedback>(view.Device, feedback));
		return view;
	}

	public PowerState State(string device) => devices.State(device);

	public DeviceView? Describe(string device) =>
		devices.Device(device) is { } registered
			? All().FirstOrDefault(view => view.Device.Equals(registered.Id, StringComparison.OrdinalIgnoreCase))
			: null;

	public bool Known(string device) => devices.Device(device) is not null;

	public string Resolve(string device) => devices.Device(device)?.Id ?? device;

	private IChannelWriter? Writer(ChannelRef channel) =>
		writers.FirstOrDefault(writer => writer.Controls(channel));

	private IEnumerable<ChannelRef> Linked(ChannelRef channel) =>
		(Writer(channel)?.Linked(channel.Channel) ?? [channel.Channel]).Select(linked => channel with { Channel = linked });

	private static string Key(ChannelRef channel) => $"{channel.Source}/{channel.Channel}";

	private HashSet<string> Outputs(VirtualDevice device) =>
		device.Channels.SelectMany(Linked).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

	public Result<VirtualDevice> Register(VirtualDevice device)
	{
		lock (_switchGate)
		{
			if (device.Channels is not { Count: > 0 } || device.Channels.Any(channel => channel is null))
				return Result.Fail<VirtualDevice>("Choose at least one output");
			if (device.Pulse && device.Channels.Any(channel => Writer(channel)?.SupportsPulse(channel) != true))
				return Result.Fail<VirtualDevice>("The selected output does not support pulses");
			if (!device.Pulse && device.Channels.Any(channel => Writer(channel)?.SupportsSwitch(channel) == false))
				return Result.Fail<VirtualDevice>("The selected output only supports pulses");

			HashSet<string> outputs = Outputs(device);
			if (_pending.Any(run => run.Outputs.Overlaps(outputs)))
				return Result.Fail<VirtualDevice>("Wait for the pending Off sequence before editing these outputs");
			if (devices.RegisteredDevices.Any(other => !string.Equals(other.Id, device.Id, StringComparison.OrdinalIgnoreCase)
				&& (device.Pulse || other.Pulse || device.OffDependency is not null || other.OffDependency is not null)
				&& outputs.Overlaps(Outputs(other))))
				return Result.Fail<VirtualDevice>("Pulse and delayed-Off devices need an output that is not shared");

			return devices.Register(device);
		}
	}

	public Result<string> Unregister(string id)
	{
		lock (_switchGate) return devices.Unregister(id);
	}

	public Result<string> Switch(string wanted, SwitchAction action, CommandOrigin origin)
	{
		using KernelModules.Lease? lease = AcquireFabric();
		if (modules is not null && lease is null) return FabricUnavailable();
		if (!Enum.IsDefined(action)) return Result.Fail<string>("Choose On, Off or Toggle");

		string id;
		SwitchAction resolved;
		Result<string> result;
		lock (_switchGate)
		{
			if (lease?.Token.IsCancellationRequested == true) return FabricUnavailable();
			if (devices.RegistrationIssue is { } issue) return Result.Fail<string>(issue);
			if (devices.ChannelIssue is { } channelIssue) return Result.Fail<string>(channelIssue);
			if (devices.Device(wanted) is not { } device) return Result.Fail<string>($"'{wanted}' is not registered");

			id = device.Id;
			DeviceView view = Describe(device.Id)!;
			resolved = action == SwitchAction.Toggle
				? view.State == PowerState.On ? SwitchAction.Off : SwitchAction.On
				: action;

			HashSet<string> outputs = Outputs(device);
			foreach (PendingOff pending in _pending.Where(run => run.Outputs.Overlaps(outputs)))
			{
				if (resolved != SwitchAction.On)
					return Result.Fail<string>("An Off sequence is already pending for these outputs");
				pending.Cancel.Cancel();
			}

			bool explicitPulse = action == SwitchAction.Toggle && device.Pulse;
			if (device.Pulse)
			{
				if (view.PulsePending) return Result.Fail<string>("Waiting for status feedback from a previous pulse");
				if (!explicitPulse && view.Uncertain) return Result.Fail<string>(view.StatusDetail ?? "Device state is unknown");
				if (!explicitPulse && (view.State == PowerState.On) == (resolved == SwitchAction.On))
					return Result.Ok($"Already {resolved.ToString().ToLowerInvariant()}");
			}

			result = resolved == SwitchAction.Off && device.OffDependency is not null && !(explicitPulse && view.Uncertain)
				? QueueOff(device, origin, explicitPulse)
				: Apply(device, resolved == SwitchAction.On ? PowerState.On : PowerState.Off, origin, explicitPulse);

		}
		if (result.IsOk && origin.IsUser)
			bus.Publish(new UserDeviceActionPerformed(id, resolved, origin, DateTimeOffset.Now));
		return result;
	}

	public Result<string> SetDesiredState(string id, SwitchAction action, CommandOrigin origin)
	{
		if (action is not (SwitchAction.On or SwitchAction.Off))
			return Result.Fail<string>("Choose On or Off");

		VirtualDevice? device = devices.RegisteredDevices.FirstOrDefault(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
		if (device is null) return Result.Fail<string>($"Registration '{id}' was removed");
		if (device.Pulse) return Result.Fail<string>("Use the device's pulse controls");
		return Switch(device.Id, action, origin);
	}

	public Result<string> ApplyAutomatic(string device, PowerState state, string reason) =>
		Switch(device, state == PowerState.On ? SwitchAction.On : SwitchAction.Off, CommandOrigin.Automation with { Reason = reason });

	private KernelModules.Lease? AcquireFabric() => modules?.TryAcquire(ModuleIds.Fabric);
	private static Result<string> FabricUnavailable() => Result.Fail<string>("Fabric is off");

	public void Restore()
	{
		if (devices.RegistrationIssue is not null || devices.ChannelIssue is not null) return;

		var written = devices.Written;
		var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (VirtualDevice device in devices.RegisteredDevices.Where(entry => !entry.Pulse))
		{
			foreach (ChannelRef channel in device.Channels)
			{
				if (!written.TryGetValue(Key(channel), out PowerState state)
					|| (state == PowerState.Off && device.OffDependency is not null)
					|| Writer(channel) is not { RestoresState: true } writer
					|| !restored.Add(Key(channel))) continue;

				ChannelRef[] linked = [.. Linked(channel)];
				restored.UnionWith(linked.Select(Key));
				if (!writer.Apply(channel, state, false).Result.IsOk)
					devices.ReconcileChannels([], state, linked);
			}
		}
	}

	private Result<string> Apply(VirtualDevice device, PowerState state, CommandOrigin origin, bool explicitPulse = false,
		List<OutputReceipt>? receipts = null)
	{
		if (!ReferenceEquals(devices.Device(device.Id), device))
			return Result.Fail<string>($"'{device.Name}' changed during the operation");
		if (!device.Pulse) return Write(device, state, origin, receipts);

		DeviceView view = Describe(device.Id)!;
		if (view.PulsePending) return Result.Fail<string>("Waiting for status feedback from a previous pulse");
		if (!explicitPulse && view.Uncertain) return Result.Fail<string>(view.StatusDetail ?? "Device state is unknown");
		if (!explicitPulse && view.State == state) return Result.Ok($"Already {state.ToString().ToLowerInvariant()}");

		ChannelRef channel = device.Channels[0];
		if (Writer(channel) is not { } writer || !writer.SupportsPulse(channel))
			return Result.Fail<string>($"No pulse writer for {Key(channel)}");
		DateTimeOffset now = DateTimeOffset.UtcNow;
		string key = Key(channel);
		if (_lastPulse.TryGetValue(key, out DateTimeOffset last) && now - last < PulseDebounce)
			return Result.Fail<string>("A pulse was just sent");
		_lastPulse[key] = now;

		// Invalidate the estimate durably before pulsing. A restart during the pulse leaves it unknown.
		if (device.StatusSensor is null && !devices.SetPulseEstimate(device.Id, null))
			return Result.Fail<string>("Could not clear the previous pulse state");
		ChannelWrite pulse = writer.Apply(channel, state, true, waitForConfirmation: receipts is null);
		if (!pulse.Result.IsOk) return pulse.Result;
		if (device.StatusSensor is not null)
			_pulseFeedback[device.Id] = new(device, view, now + PulseFeedbackTimeout);

		bool ReconcilePulse()
		{
			if (device.StatusSensor is not null || view.Uncertain) return true;
			PowerState next = view.State == PowerState.On ? PowerState.Off : PowerState.On;
			if (!devices.SetPulseEstimate(device.Id, next)) return false;
			bus.Publish(new DeviceStateChanged(device.Id, next, origin, DateTimeOffset.Now));
			return true;
		}

		if (pulse.Receipt is { } receipt) receipts?.Add(new(device.Name, receipt, pulse.IsCurrent, ReconcilePulse));
		if (pulse.Confirmed && !ReconcilePulse()) return Result.Fail<string>("Pulse sent. Could not save the inferred state");
		return Result.Ok(pulse.Confirmed ? "Pulse sent" : "Pulse requested");
	}

	private Result<string> QueueOff(VirtualDevice device, CommandOrigin origin, bool explicitPulse)
	{
		var chain = new List<VirtualDevice> { device };
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { device.Id };
		var outputs = Outputs(device);
		string? missing = null;

		while (chain[^1].OffDependency is { } link)
		{
			if (devices.RegisteredDevices.FirstOrDefault(entry => entry.Id.Equals(link.Device, StringComparison.OrdinalIgnoreCase))
				is not { } dependency)
			{
				missing = $"Dependency '{link.Device}' is unavailable";
				break;
			}
			HashSet<string> linked = Outputs(dependency);
			if (!seen.Add(dependency.Id) || outputs.Overlaps(linked))
				return Result.Fail<string>("Off dependencies overlap or form a cycle");
			outputs.UnionWith(linked);
			chain.Add(dependency);
		}

		if (_pending.Any(run => !run.Cancel.IsCancellationRequested && run.Outputs.Overlaps(outputs)))
			return Result.Fail<string>("An Off sequence already uses these outputs");

		KernelModules.Lease? lease = AcquireFabric();
		if (modules is not null && lease is null) return FabricUnavailable();
		var pending = new PendingOff(outputs);
		_pending.Add(pending);
		pending.Work = Task.Run(() => FinishOff(chain, missing, pending, origin, explicitPulse, lease));
		return Result.Ok($"Off sequence queued for {device.Name}");
	}

	private async Task FinishOff(List<VirtualDevice> chain, string? missing, PendingOff pending, CommandOrigin origin,
		bool explicitPulse, KernelModules.Lease? lease)
	{
		using (lease)
		using (var stop = CancellationTokenSource.CreateLinkedTokenSource(pending.Cancel.Token, lease?.Token ?? default))
		try
		{
			var failures = new List<string>();
			var receipts = new List<OutputReceipt>();
			if (missing is not null) failures.Add(missing);
			Result<string> result = Result.Ok("Off");

			long attemptedAt = Stopwatch.GetTimestamp();
			for (int index = chain.Count - 1; index >= 0; index--)
			{
				VirtualDevice device = chain[index];
				if (device.OffDependency is { } step)
				{
					TimeSpan remaining = TimeSpan.FromSeconds(step.DelaySeconds) - Stopwatch.GetElapsedTime(attemptedAt);
					if (remaining > TimeSpan.Zero) await Task.Delay(remaining, stop.Token);
				}
				lock (_switchGate)
				{
					stop.Token.ThrowIfCancellationRequested();
					attemptedAt = Stopwatch.GetTimestamp();
					try
					{
						result = Apply(device, PowerState.Off, origin, index == 0 && explicitPulse, index == 0 ? null : receipts);
					}
					catch (Exception ex) { result = Result.Fail<string>(ex.Message); }
				}
				if (!result.IsOk) failures.Add($"{device.Name}: {result.Error}");
			}

			foreach (OutputReceipt receipt in receipts)
			{
				Result<string> completion = await receipt.Completion.WaitAsync(stop.Token);
				if (!completion.IsOk)
				{
					failures.Add($"{receipt.Device}: {completion.Error}");
					continue;
				}

				lock (_switchGate)
				{
					stop.Token.ThrowIfCancellationRequested();
					if (receipt.IsCurrent?.Invoke() == false)
						failures.Add($"{receipt.Device}: Output connection changed");
					else if (!receipt.Reconcile())
						failures.Add($"{receipt.Device}: Could not save confirmed state");
				}
			}

			notifications.Raise(NotificationSource.Devices,
				result.IsOk ? $"{chain[0].Name}: {result.Value}" : $"Could not turn {chain[0].Name} off",
				failures.Count == 0 ? NotificationLevel.Info : NotificationLevel.Warning,
				failures.Count == 0 ? null : string.Join(". ", failures), type: $"device-off:{chain[0].Id}");
		}
		catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
		catch (Exception ex)
		{
			Log.Error("Devices", $"Off sequence failed: {ex.Message}");
		}
		finally
		{
			lock (_switchGate) _pending.Remove(pending);
			pending.Cancel.Dispose();
		}
	}

	private Result<string> Write(VirtualDevice registered, PowerState state, CommandOrigin origin, List<OutputReceipt>? receipts)
	{
		var confirmed = new List<ChannelRef>();
		var uncertain = new List<ChannelRef>();
		var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		string? failure = null;

		foreach (ChannelRef channel in registered.Channels)
		{
			if (!visited.Add(Key(channel))) continue;
			if (Writer(channel) is not { } writer || !writer.SupportsSwitch(channel))
			{
				failure = $"No writer for {Key(channel)}";
				uncertain.Add(channel);
				break;
			}

			ChannelRef[] linked = [.. Linked(channel)];
			visited.UnionWith(linked.Select(Key));
			ChannelWrite written = writer.Apply(channel, state, false, waitForConfirmation: receipts is null);
			if (!written.Result.IsOk)
			{
				failure = $"{Key(channel)}: {written.Result.Error}";
				uncertain.AddRange(linked);
				break;
			}
			if (written.Confirmed) confirmed.AddRange(linked);
			else
			{
				uncertain.AddRange(linked);
				if (written.Receipt is { } receipt)
					receipts?.Add(new(registered.Name, receipt, written.IsCurrent, () => Reconcile(linked, state, [], origin)));
			}
		}

		if (!Reconcile(confirmed, state, uncertain, origin)) failure = string.Join(". ", new[] { failure, "Could not save the confirmed output states" }.Where(value => value is not null));
		if (failure is not null)
		{
			string detail = confirmed.Count == 0 ? failure : $"{failure}. Confirmed: {string.Join(", ", confirmed.Select(Key))}";
			return Result.Fail<string>(detail);
		}
		Log.Write("Devices", $"{registered.Name}: {state} requested by {origin}");
		return Result.Ok(uncertain.Count == 0 ? state.ToString() : $"{state} requested. Awaiting output feedback");
	}

	private bool Reconcile(IReadOnlyList<ChannelRef> confirmed, PowerState state,
		IReadOnlyList<ChannelRef> uncertain, CommandOrigin origin)
	{
		var (changed, saved) = devices.ReconcileChannels(confirmed, state, uncertain);
		foreach ((string touched, PowerState now) in changed)
			bus.Publish(new DeviceStateChanged(touched, now, origin, DateTimeOffset.Now));
		return saved;
	}

	internal Task CancelPendingOff()
	{
		lock (_switchGate)
		{
			foreach (PendingOff pending in _pending) pending.Cancel.Cancel();
			return Task.WhenAll(_pending.Select(pending => pending.Work));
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

		return await computer.Send(command, argument, token);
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
