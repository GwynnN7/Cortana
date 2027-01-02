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
public sealed record PulseOperationChanged(string Device, DateTimeOffset At) : IDomainEvent;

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

	private sealed record OutputReceipt(string Device, Task<Result<string>> Completion, Func<bool>? IsCurrent, Func<bool> Reconcile,
		Task? PressSent = null);

	private readonly Lock _switchGate = new();
	private readonly List<PendingOff> _pending = [];
	private readonly ConcurrentDictionary<string, byte> _activePulses = new(StringComparer.OrdinalIgnoreCase);
	public IReadOnlyList<DeviceView> All() => [.. devices.Devices(automation.OverrideUntil).Select(ShowPulseProgress)];

	private DeviceView ShowPulseProgress(DeviceView view)
	{
		if (devices.Device(view.Device) is { } registered)
		{
			if (registered.Channels.Any(channel => _activePulses.ContainsKey(Key(channel))))
				return view with { PulsePending = true, StatusDetail = "Output is pulsing" };
			if (PulseUsesOutput(Outputs(registered)))
				return view with { PulsePending = true, StatusDetail = "Waiting to release output" };
		}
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

	private bool PulseUsesOutput(IEnumerable<string> outputs) =>
		outputs.Any(key => _activePulses.ContainsKey(key) || devices.HasPulseRelease(key));

	public Result<VirtualDevice> Register(VirtualDevice device)
	{
		lock (_switchGate)
		{
			if (device.Channels is not { Count: > 0 } || device.Channels.Any(channel => channel is null))
				return Result.Fail<VirtualDevice>("Choose at least one output");
			HashSet<string> outputs = Outputs(device);
			if (devices.Device(device.Id) is { } previous) outputs.UnionWith(Outputs(previous));
			if (PulseUsesOutput(outputs))
				return Result.Fail<VirtualDevice>("Wait for the pulse output to be released before editing these outputs");
			if (_pending.Any(run => run.Outputs.Overlaps(outputs)))
				return Result.Fail<VirtualDevice>("Wait for the pending Off sequence before editing these outputs");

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
			if (PulseUsesOutput(outputs)) return Result.Fail<string>("Wait for the pulse output to be released");
			foreach (PendingOff pending in _pending.Where(run => run.Outputs.Overlaps(outputs)))
			{
				if (resolved != SwitchAction.On)
					return Result.Fail<string>("An Off sequence is already pending for these outputs");
				pending.Cancel.Cancel();
			}

			bool explicitPulse = action == SwitchAction.Toggle && device.Pulse;
			if (device.Pulse)
			{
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
					|| Linked(channel).Any(output => devices.HasPulseRelease(Key(output))) || !restored.Add(Key(channel))) continue;

				ChannelRef[] linked = [.. Linked(channel)];
				restored.UnionWith(linked.Select(Key));
				if (!writer.Apply(channel, state).Result.IsOk)
					devices.ReconcileChannels([], state, linked);
			}
		}
	}

	private Result<string> Apply(VirtualDevice device, PowerState state, CommandOrigin origin, bool explicitPulse = false,
		List<OutputReceipt>? receipts = null)
	{
		if (!ReferenceEquals(devices.Device(device.Id), device))
			return Result.Fail<string>($"'{device.Name}' changed during the operation");
		HashSet<string> outputs = Outputs(device);
		if (PulseUsesOutput(outputs)) return Result.Fail<string>("Wait for the pulse output to be released");
		if (!device.Pulse) return Write(device, state, origin, receipts);

		DeviceView view = Describe(device.Id)!;
		if (!explicitPulse && view.Uncertain) return Result.Fail<string>(view.StatusDetail ?? "Device state is unknown");
		if (!explicitPulse && view.State == state) return Result.Ok($"Already {state.ToString().ToLowerInvariant()}");

		ChannelRef channel = device.Channels[0];
		if (Writer(channel) is not { } writer) return Result.Fail<string>($"No writer for {Key(channel)}");
		if (!devices.IsOnline(channel.Source)) return Result.Fail<string>($"{channel.Source} is offline");
		if (device.PulseDurationMs is < VirtualDevice.MinPulseDurationMs or > VirtualDevice.MaxPulseDurationMs)
			return Result.Fail<string>("Invalid pulse duration");

		KernelModules.Lease? lease = AcquireFabric();
		if (modules is not null && lease is null) return FabricUnavailable();
		ChannelRef[] linked = [.. Linked(channel)];
		bool wasHeld = linked.Any(output => devices.Written.GetValueOrDefault(Key(output)) == PowerState.On);
		if (!devices.PreparePulse(channel, outputs))
		{
			lease?.Dispose();
			return Result.Fail<string>("Could not save the pending pulse release");
		}

		foreach (string key in outputs) _activePulses[key] = 0;
		var pressSent = receipts is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var work = Task.Run(() => RunPulse(device, view, channel, linked, outputs, writer, wasHeld, origin, lease, pressSent));
		receipts?.Add(new(device.Name, work, null, static () => true, pressSent!.Task));
		bus.Publish(new PulseOperationChanged(device.Id, DateTimeOffset.Now));
		return Result.Ok("Pulse queued");
	}

	private async Task<Result<string>> RunPulse(VirtualDevice device, DeviceView before, ChannelRef channel,
		ChannelRef[] linked, HashSet<string> outputs, IChannelWriter writer, bool wasHeld, CommandOrigin origin,
		KernelModules.Lease? lease, TaskCompletionSource? pressSent)
	{
		using (lease)
		{
			CancellationToken stop = lease?.Token ?? default;
			bool reportFailure = pressSent is null;
			var press = new ChannelWrite(Result.Fail<string>("Pulse canceled"));
			ChannelWrite release;
			try
			{
				// A switch registration may have left this output held down.
				ChannelWrite idle = wasHeld ? await ConfirmWrite(WriteEdge(writer, channel, PowerState.Off)) : new(Result.Ok("Idle"));
				if (idle.Result.IsOk)
				{
					if (wasHeld) await Task.Delay(VirtualDevice.DefaultPulseDurationMs, stop);
					stop.ThrowIfCancellationRequested();
					press = WriteEdge(writer, channel, PowerState.On);
					pressSent?.TrySetResult();
					if (press.Result.IsOk) await Task.Delay(device.PulseDurationMs, stop);
				}
				else press = idle;
			}
			catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
			catch (Exception ex) { press = new(Result.Fail<string>(ex.Message)); }
			finally
			{
				pressSent?.TrySetResult();
				// Always send the release, even if the press failed or the module is stopping.
				release = WriteEdge(writer, channel, PowerState.Off);
			}

			try
			{
				release = await ConfirmWrite(release);
				press = await ConfirmWrite(press);
				lock (_switchGate)
				{
					bool completed = press.Confirmed && release.Confirmed && !stop.IsCancellationRequested;
					(string Device, PowerState State)? estimate = completed && device.StatusSensor is null && !before.Uncertain
						&& ReferenceEquals(devices.Device(device.Id), device)
						? (device.Id, before.State == PowerState.On ? PowerState.Off : PowerState.On) : null;
					bool saved = ReconcileRelease(channel, linked, release, origin, estimate);
					if (!saved) return ReportPulseFailure(device, Result.Fail<string>("Could not save the pulse release"), reportFailure);
					if (!release.Result.IsOk) return ReportPulseFailure(device, release.Result, reportFailure);
					if (!press.Result.IsOk) return ReportPulseFailure(device, press.Result, reportFailure);
					return Result.Ok(completed ? "Pulse sent" : "Pulse ended without confirmation of both edges");
				}
			}
			finally
			{
				lock (_switchGate)
					foreach (string key in outputs) _activePulses.TryRemove(key, out _);
				bus.Publish(new PulseOperationChanged(device.Id, DateTimeOffset.Now));
			}
		}
	}

	private static ChannelWrite WriteEdge(IChannelWriter writer, ChannelRef channel, PowerState state)
	{
		try { return writer.Apply(channel, state, waitForConfirmation: false); }
		catch (Exception ex) { return new(Result.Fail<string>(ex.Message)); }
	}

	private static async Task<ChannelWrite> ConfirmWrite(ChannelWrite write)
	{
		if (write.Receipt is not { } receipt) return write;
		try
		{
			Result<string> result = await receipt;
			if (result.IsOk && write.IsCurrent?.Invoke() == false)
				result = Result.Fail<string>("Output connection changed");
			return new(result, Confirmed: result.IsOk);
		}
		catch (Exception ex) { return new(Result.Fail<string>(ex.Message)); }
	}

	private bool ReconcileRelease(ChannelRef channel, ChannelRef[] linked, ChannelWrite release, CommandOrigin origin,
		(string Device, PowerState State)? estimate = null) =>
		Reconcile(release.Confirmed ? linked : [], PowerState.Off, release.Confirmed ? [] : linked, origin,
			release.Result.IsOk ? channel : null, estimate);

	private Result<string> ReportPulseFailure(VirtualDevice device, Result<string> failure, bool report)
	{
		if (report) notifications.Raise(NotificationSource.Devices, $"{device.Name}: Pulse failed", NotificationLevel.Warning,
			failure.Error, type: $"pulse:{device.Id}", category: NotificationCategory.System);
		return failure;
	}

	internal async Task RecoverPulseReleases(CancellationToken token)
	{
		using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
		while (await timer.WaitForNextTickAsync(token))
		{
			foreach (ChannelRef channel in devices.PendingPulseReleases())
			{
				IChannelWriter? writer;
				lock (_switchGate)
				{
					token.ThrowIfCancellationRequested();
					if (_activePulses.ContainsKey(Key(channel)) || !devices.HasPulseRelease(Key(channel))) continue;
					writer = Writer(channel);
				}
				if (writer is null) continue;
				ChannelWrite released = await ConfirmWrite(WriteEdge(writer, channel, PowerState.Off));
				if (released.Result.IsOk)
					lock (_switchGate) ReconcileRelease(channel, [.. Linked(channel)], released, CommandOrigin.Automation);
			}
		}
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
			// The delay lets a dependency finish shutting down, so it only applies if it was not already off
			bool dependencyWasOn = true;
			for (int index = chain.Count - 1; index >= 0; index--)
			{
				VirtualDevice device = chain[index];
				if (device.OffDependency is { } step && dependencyWasOn)
				{
					TimeSpan remaining = TimeSpan.FromSeconds(step.DelaySeconds) - Stopwatch.GetElapsedTime(attemptedAt);
					if (remaining > TimeSpan.Zero) await Task.Delay(remaining, stop.Token);
				}
				Task? pressSent = null;
				lock (_switchGate)
				{
					stop.Token.ThrowIfCancellationRequested();
					attemptedAt = Stopwatch.GetTimestamp();
					DeviceView? current = Describe(device.Id);
					dependencyWasOn = current is null || current.Uncertain || current.State != PowerState.Off;
					try
					{
						int before = receipts.Count;
						result = Apply(device, PowerState.Off, origin, index == 0 && explicitPulse, index == 0 && !device.Pulse ? null : receipts);
						if (receipts.Count > before) pressSent = receipts[before].PressSent;
					}
					catch (Exception ex) { result = Result.Fail<string>(ex.Message); }
				}
				if (pressSent is not null)
				{
					await pressSent.WaitAsync(stop.Token);
					attemptedAt = Stopwatch.GetTimestamp();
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
				failures.Count == 0 ? null : string.Join(". ", failures), type: $"device-off:{chain[0].Id}",
				category: failures.Count == 0 ? NotificationCategory.Activity : NotificationCategory.System);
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
			if (Writer(channel) is not { } writer)
			{
				failure = $"No writer for {Key(channel)}";
				uncertain.Add(channel);
				break;
			}

			ChannelRef[] linked = [.. Linked(channel)];
			visited.UnionWith(linked.Select(Key));
			ChannelWrite written = writer.Apply(channel, state, waitForConfirmation: receipts is null);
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
		if (confirmed.Any(channel => channel.Source.Equals(SourceIds.Raspberry, StringComparison.OrdinalIgnoreCase)
			&& channel.Channel.Equals("display", StringComparison.OrdinalIgnoreCase)))
			ObserveDisplayBrightness();
		if (failure is not null)
		{
			string detail = confirmed.Count == 0 ? failure : $"{failure}. Confirmed: {string.Join(", ", confirmed.Select(Key))}";
			return Result.Fail<string>(detail);
		}
		Log.Write("Devices", $"{registered.Name}: {state} requested by {origin}");
		return Result.Ok(uncertain.Count == 0 ? state.ToString() : $"{state} requested. Awaiting output feedback");
	}

	private bool Reconcile(IReadOnlyList<ChannelRef> confirmed, PowerState state,
		IReadOnlyList<ChannelRef> uncertain, CommandOrigin origin, ChannelRef? released = null, (string Device, PowerState State)? estimate = null)
	{
		var (changed, saved) = devices.ReconcileChannels(confirmed, state, uncertain, released, estimate);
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

		Result<string> result = await computer.Send(command, argument, token);
		if (result.IsOk && origin.IsUser)
			bus.Publish(new UserCommandActionPerformed(BindRules.CommandHoldKey(command), origin, DateTimeOffset.Now));
		return result;
	}

	// ---------- the Raspberry ----------

	public Task<Result<string>> CommandRaspberry(RaspberryCommand command, string argument, CancellationToken token = default) =>
		CommandRaspberry(command, argument, CommandOrigin.Internal, token);

	public async Task<Result<string>> CommandRaspberry(RaspberryCommand command, string argument, CommandOrigin origin, CancellationToken token = default)
	{
		using KernelModules.Lease? lease = AcquireFabric();
		if (modules is not null && lease is null) return FabricUnavailable();
		using var operation = lease is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);

		if (command == RaspberryCommand.SetBrightness)
			RememberDisplayBrightness(host.DisplayBrightness);

		Result<string> result = command switch
		{
			RaspberryCommand.Shutdown => host.PowerOff(),
			RaspberryCommand.Reboot => host.Reboot(),
			RaspberryCommand.RunShellCommand => await host.RunShellCommand(argument, operation?.Token ?? token),
			RaspberryCommand.SetBrightness => host.SetDisplayBrightness(argument),
			_ => Result.Fail<string>($"Unknown command '{command}'")
		};

		if (result.IsOk && origin.IsUser)
			bus.Publish(new UserCommandActionPerformed(BindRules.CommandHoldKey(command), origin, DateTimeOffset.Now));

		if (result.IsOk && command == RaspberryCommand.SetBrightness)
			SyncDisplayState(origin);

		return result;
	}

	public async Task<Result<string>> ExecuteAction(ScheduleAction action, CommandOrigin origin, CancellationToken token = default)
	{
		switch (action.Type)
		{
			case ScheduleActionType.CommandComputer:
				if (!Enum.TryParse(action.Target, true, out ComputerCommand computerCommand) || !Enum.IsDefined(computerCommand))
					return Result.Fail<string>($"Unknown computer command '{action.Target}'");
				return await CommandComputer(computerCommand, action.Value, origin, token);

			case ScheduleActionType.CommandRaspberry:
				if (!Enum.TryParse(action.Target, true, out RaspberryCommand raspberryCommand) || !Enum.IsDefined(raspberryCommand))
					return Result.Fail<string>($"Unknown raspberry command '{action.Target}'");
				return await CommandRaspberry(raspberryCommand, action.Value, origin, token);

			case ScheduleActionType.SwitchDevice:
				if (!Enum.TryParse(action.Value, true, out SwitchAction switchAction) || !Enum.IsDefined(switchAction))
					return Result.Fail<string>($"Unknown device action '{action.Value}'");
				return Switch(action.Target, switchAction, origin);

			default:
				return Result.Fail<string>($"Unsupported rule action '{action.Type}'");
		}
	}

	private void RememberDisplayBrightness(int? level)
	{
		if (level is not > 0) return;
		foreach (IBacklightMemory memory in writers.OfType<IBacklightMemory>()) memory.Remember(level);
	}

	private void ObserveDisplayBrightness()
	{
		if (host.DisplayBrightness is not { } level) return;
		RememberDisplayBrightness(level);
		DateTimeOffset now = DateTimeOffset.Now;
		devices.Observe(SourceIds.Raspberry, new Dictionary<string, double> { ["brightness"] = level }, now);
		bus.Publish(new SensorReadingReceived(now));
	}

	private void SyncDisplayState(CommandOrigin origin)
	{
		if (host.DisplayBrightness is not { } level) return;
		RememberDisplayBrightness(level);
		DateTimeOffset now = DateTimeOffset.Now;
		devices.Observe(SourceIds.Raspberry, new Dictionary<string, double> { ["brightness"] = level }, now);
		SourceDescriptor? pi = devices.Sources.FirstOrDefault(source => source.Id.Equals(SourceIds.Raspberry, StringComparison.OrdinalIgnoreCase));
		if (pi?.Outputs.Contains("display", StringComparer.OrdinalIgnoreCase) == true)
			Reconcile([new ChannelRef(SourceIds.Raspberry, "display")], level > 0 ? PowerState.On : PowerState.Off, [], origin);
		bus.Publish(new SensorReadingReceived(now));
	}

	public IReadOnlyList<RaspberryInfoView> CachedHostInformation() => HostInformation(host.CachedPublicIpAddress);

	public async Task<IReadOnlyList<RaspberryInfoView>> HostInformation(CancellationToken token = default) =>
		HostInformation(await host.PublicIpAddress(token));

	private IReadOnlyList<RaspberryInfoView> HostInformation(string publicIp) =>
	[
		new(RaspberryInfo.Temperature, Units.Number(host.CpuTemperature), Units.For(RaspberryInfo.Temperature)),
		new(RaspberryInfo.Location, host.Location.ToString(), ""),
		new(RaspberryInfo.Gateway, host.Gateway, ""),
		new(RaspberryInfo.PublicIp, publicIp, ""),
		new(RaspberryInfo.Brightness, host.DisplayBrightness?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", Units.For(RaspberryInfo.Brightness))
	];

	public async Task<Result<string>> HostInformation(RaspberryInfo info, CancellationToken token = default) => info switch
	{
		RaspberryInfo.Temperature => Result.Ok(Units.Number(host.CpuTemperature)),
		RaspberryInfo.Location => Result.Ok(host.Location.ToString()),
		RaspberryInfo.Gateway => Result.Ok(host.Gateway),
		RaspberryInfo.PublicIp => Result.Ok(await host.PublicIpAddress(token)),
		RaspberryInfo.Brightness => host.DisplayBrightness is { } brightness
			? Result.Ok(brightness.ToString(System.Globalization.CultureInfo.InvariantCulture))
			: Result.Fail<string>("No display backlight available"),
		_ => Result.Fail<string>($"Unknown property '{info}'")
	};
}
