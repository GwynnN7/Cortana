using System.Collections.Concurrent;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Settings;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Automation;

/// What the engine needs to read about the world
public interface IAutomationWorld
{
	PowerState DeviceState(string device);
	bool ComputerConnected { get; }
	bool SourcesOnline { get; }
	bool CriticalSourcesOnline { get; }
	bool WarningActive { get; }
	bool DesktopBusy { get; }
	IReadOnlyList<Composite> Composites { get; }
	Fabric.Reading? Read(string sensor);
	string DeviceName(string device);
	IReadOnlyList<Bind> Binds { get; }
}

/// What the engine is allowed to do
public interface IAutomationEffects
{
	void SwitchDevice(string device, PowerState state, string reason);
	void RunAction(string bindName, ScheduleAction action, string reason) { }
	void Observe(string sensor, double value);
	void Compute(string composite, double value);
	void TellComputer(string message);
	void Notify(NotificationSource source, string message, string type, NotificationLevel level = NotificationLevel.Info, string? reason = null);
	void Publish(IDomainEvent domainEvent);
}

/// Owns every runtime concept that decides whether Cortana acts
public sealed class AutomationEngine(SettingsStore settings, DayNightClock clock, IAutomationWorld world, IAutomationEffects effects) : ISleepHost
{
	private SleepEngine sleep => field ??= new SleepEngine(settings, world, effects, this);

	public SleepEngine Sleep => sleep;

	public bool AutomationEnabled => Enabled;

	public void ClearHolds()
	{
		List<string> cleared;
		lock (_gate)
		{
			cleared = [.. _overrides.Keys];
			_overrides.Clear();
		}

		foreach (string device in cleared) effects.Publish(new DeviceHoldChanged(device, null, DateTimeOffset.Now));
	}

	public void Reevaluate() => Evaluate();

	public Result<string> RequestSleepMode(SwitchAction action, CommandOrigin origin) => sleep.Request(action, origin);

	private const int DecisionHistory = 40;

	private readonly Lock _gate = new();
	private readonly Lock _evaluateGate = new();
	private readonly ConcurrentQueue<DecisionRecord> _decisions = new();

	private bool _started;


	private readonly Dictionary<string, DateTimeOffset> _overrides = new(StringComparer.OrdinalIgnoreCase);

	/// Last latched state of each command bind so commands fire on transitions rather than every tick
	private readonly Dictionary<string, (Bind Definition, PowerState State)> _commandState = new(StringComparer.OrdinalIgnoreCase);

	/// What each composite was worth last time it was worked out. This is the whole of presence's
	/// memory now: the hold window and the "may keep it, may not start it" latch both live in here
	private readonly Dictionary<string, (Composite Definition, Fabric.CompositeState State)> _composed = new(StringComparer.OrdinalIgnoreCase);

	private string _lastDecision = "not evaluated yet";
	private readonly ConcurrentDictionary<string, BindStatusView> _bindStatus = new(StringComparer.OrdinalIgnoreCase);

	public bool SleepMode => sleep.Active;

	public bool Enabled => settings.Flag(SettingKey.AutomationEnabled);

	public TimeContext Context => clock.Context;

	public DateTimeOffset? OverrideUntil(string device)
	{
		lock (_gate) return _overrides.TryGetValue(device, out DateTimeOffset until) && until > DateTimeOffset.Now ? until : null;
	}

	public IReadOnlyList<DecisionRecord> Decisions => [.. _decisions.Reverse()];

	// ---------- lifecycle ----------

	/// Startup establishes the current context
	public void Start()
	{
		clock.Establish(DateTimeOffset.Now);
		lock (_gate) _started = true;

		Record("startup", "ready", $"time context is {Context}");
		Evaluate();
	}

	internal void Reset()
	{
		lock (_evaluateGate)
		lock (_gate)
		{
			_started = false;
			_overrides.Clear();
			_composed.Clear();
			_commandState.Clear();
			_bindStatus.Clear();
			sleep.Reset();
		}
	}

	/// Called on a short cadence. Everything time-based expires here
	public void Tick()
	{
		if (!_started) return;

		DateTimeOffset now = DateTimeOffset.Now;

		if (clock.Advance(now) is { } current)
		{
			effects.Publish(new TimeContextChanged(current, now));
			if (current == TimeContext.Night) sleep.OnNightStarted();
			else sleep.OnMorningStarted();
		}

		bool reevaluate = sleep.Tick(now);

		List<string> expired;
		lock (_gate)
		{
			expired = [.. _overrides.Where(entry => entry.Value <= now).Select(entry => entry.Key)];
			foreach (string device in expired) _overrides.Remove(device);
		}

		foreach (string device in expired)
		{
			effects.Publish(new DeviceHoldChanged(device, null, now));
			effects.Notify(NotificationSource.Automation, "Automation resumed", $"hold:{device}", reason: $"the hold on {device} expired");
			reevaluate = true;
		}

		// The tick and readings must use the same lock: both write the composite latches.
		lock (_evaluateGate)
		{
			if (Compose(now)) reevaluate = true;
			if (reevaluate) Pass();
		}
	}

	// ---------- inputs ----------

	public void OnSensorReading()
	{
		Evaluate();
	}

	public void OnComputerConnected()
	{
		sleep.OnComputerConnected();
		Evaluate();
	}

	public void OnComputerDisconnected()
	{
		sleep.OnComputerDisconnected();
		Evaluate();
	}

	/// A user handling a device is both a possible wake signal and the start of a manual override
	public void OnUserDeviceAction(string device)
	{
		DateTimeOffset now = DateTimeOffset.Now;

		sleep.OnUserAction(device);

		if (!Enabled || !Managed.Contains(device, StringComparer.OrdinalIgnoreCase)) return;

		TimeSpan duration = SleepMode
			? settings.Minutes(SettingKey.SleepManualOverrideMinutes)
			: settings.Minutes(SettingKey.ManualOverrideMinutes);

		bool started;
		lock (_gate)
		{
			started = !_overrides.TryGetValue(device, out DateTimeOffset until) || until <= now;
			if (started) _overrides[device] = now + duration;
		}

		if (!started) return;

		Record(device.ToString(), "manual override", $"held for {duration.TotalMinutes:0} minutes");
		effects.Publish(new DeviceHoldChanged(device, now + duration, now));
		effects.Notify(NotificationSource.Automation, $"Automation held {duration.TotalMinutes:0}m", $"hold:{device}",
			reason: $"a user action on {device} while automation was in control");
	}

	/// A user manually invoking a command pauses binds targeting that command and clears their latched state
	public void OnUserCommandAction(string targetKey)
	{
		DateTimeOffset now = DateTimeOffset.Now;

		if (!Enabled || !Managed.Contains(targetKey, StringComparer.OrdinalIgnoreCase)) return;

		TimeSpan duration = SleepMode
			? settings.Minutes(SettingKey.SleepManualOverrideMinutes)
			: settings.Minutes(SettingKey.ManualOverrideMinutes);

		bool started;
		lock (_evaluateGate)
		{
			foreach (Bind bind in world.Binds)
				if (BindRules.IsCommandBind(bind) && BindRules.HoldKeys(bind).Contains(targetKey, StringComparer.OrdinalIgnoreCase))
					_commandState.Remove(bind.Id);

			lock (_gate)
			{
				started = !_overrides.TryGetValue(targetKey, out DateTimeOffset until) || until <= now;
				if (started) _overrides[targetKey] = now + duration;
			}
		}

		if (!started) return;

		string label = HoldLabel(targetKey);
		Record(label, "manual override", $"held for {duration.TotalMinutes:0} minutes");
		effects.Publish(new DeviceHoldChanged(targetKey, now + duration, now));
		effects.Notify(NotificationSource.Automation, $"Automation held {duration.TotalMinutes:0}m", $"hold:{targetKey}",
			reason: $"a user action on {label} while automation was in control");
	}

	public void OnAutomationChanged(bool enabled, CommandOrigin origin)
	{
		ReleaseHolds($"automation turned {(enabled ? "on" : "off")}", evaluate: false);

		if (!enabled)
		{
			sleep.Suspend();
			Record("automation", "disabled", $"requested by {origin}");
			return;
		}

		Record("automation", "enabled", $"requested by {origin}");

		if (SleepMode && origin.IsUser && Context == TimeContext.Day)
		{
			sleep.Request(SwitchAction.Off, origin);
			return;
		}

		Evaluate();
	}

	public void OnSettingsChanged(SettingKey key)
	{
		if (NotificationSettings.Sources.Values.Contains(key)) return;
		if (key is SettingKey.NotificationsEnabled or SettingKey.NotifyAndroid or SettingKey.NotifyWeb or SettingKey.NotifyTelegram
			or SettingKey.NotifyDiscord or SettingKey.HardwareOfflineLevel or SettingKey.HardwareOnlineLevel) return;
		Evaluate();
	}

	// ---------- sleep ----------

	// ---------- evaluation ----------

	/// Readings, the tick and the computer all reach this from their own threads, and a device must
	/// only be switched once, so the whole pass is serialised
	public void Evaluate()
	{
		lock (_evaluateGate) Pass();
	}

	private void Pass()
	{
		DateTimeOffset now = DateTimeOffset.Now;

		effects.Observe(SensorIds.Night, Context == TimeContext.Night ? 1 : 0);
		effects.Observe(SensorIds.Sleep, SleepMode ? 1 : 0);

		Compose(now);

		string[] live = [.. world.Binds.Select(bind => bind.Id)];
		foreach (string stale in _bindStatus.Keys.Where(id => !live.Contains(id, StringComparer.OrdinalIgnoreCase)))
			_bindStatus.TryRemove(stale, out _);
		foreach (string stale in _commandState.Keys.Where(id => !live.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray())
			_commandState.Remove(stale);

		if (!Enabled)
		{
			_lastDecision = "automation is off";
			foreach (Bind bind in world.Binds) Status(bind, "off", "automation is off");
			return;
		}

		foreach (Bind bind in world.Binds)
		{
			string? heldKey = null;
			lock (_gate)
			{
				foreach (string key in BindRules.HoldKeys(bind))
				{
					if (_overrides.TryGetValue(key, out DateTimeOffset until) && until > now)
					{
						heldKey = key;
						break;
					}
				}
			}

			if (heldKey is not null)
			{
				string heldLabel = BindRules.IsCommandBind(bind) ? HoldLabel(heldKey) : world.DeviceName(bind.Device);
				_lastDecision = $"{heldLabel} is under a manual hold";
				Status(bind, "held", $"{heldLabel} is under a manual hold");
				continue;
			}

			if (bind.RespectDesktopBusy && world.DesktopBusy)
			{
				_lastDecision = "the computer is busy with a game or something fullscreen";
				Status(bind, "held", "the computer is busy with a game or something fullscreen");
				continue;
			}

			if (BindRules.IsCommandBind(bind))
			{
				EvaluateCommandBind(bind);
				continue;
			}

			bool isOn = world.DeviceState(bind.Device) == PowerState.On;

			BindDecision decision = BindRules.Decide(bind, isOn, world.Read);

			_lastDecision = decision.Reason;
			Status(bind, decision.Suspended ? "suspended" : decision.Target?.ToString().ToLowerInvariant() ?? "waiting",
				decision.Reason, decision.Suspended);

			if (decision.Target is not { } target || target == (isOn ? PowerState.On : PowerState.Off)) continue;

			Record(bind.Device, $"requested {target.ToString().ToLowerInvariant()}", decision.Reason);
			effects.SwitchDevice(bind.Device, target, decision.Reason);
		}
	}

	private void EvaluateCommandBind(Bind bind)
	{
		bool hasPrevious = _commandState.TryGetValue(bind.Id, out var previous) && previous.Definition == bind;
		bool wasActive = hasPrevious && previous.State == PowerState.On;

		BindDecision decision = BindRules.DecideCommand(bind, wasActive, world.Read);

		_lastDecision = decision.Reason;
		string outcome = decision.Suspended
			? "suspended"
			: decision.Target switch
			{
				PowerState.On => "active",
				PowerState.Off => "inactive",
				_ => "waiting"
			};
		Status(bind, outcome, decision.Reason, decision.Suspended);

		if (decision.Target is not { } target) return;
		if (hasPrevious && previous.State == target) return;

		_commandState[bind.Id] = (bind, target);

		ScheduleAction? action = target == PowerState.On
			? bind.OnAction
			: bind.OffAction is not null && (hasPrevious || bind.OnAction is not null)
				? bind.OffAction
				: null;

		if (action is null) return;

		string label = bind.Name.Length > 0 ? bind.Name : bind.Id;
		Record(label, $"ran {BindRules.DescribeAction(action)}", decision.Reason);
		effects.RunAction(label, action, decision.Reason);
	}

	private static string HoldLabel(string key)
	{
		if (key.StartsWith("command:raspberry:", StringComparison.OrdinalIgnoreCase))
			return $"Raspberry {key["command:raspberry:".Length..]}";
		if (key.StartsWith("command:computer:", StringComparison.OrdinalIgnoreCase))
			return $"Computer {key["command:computer:".Length..]}";
		return key;
	}

	private void Status(Bind bind, string outcome, string reason, bool suspended = false) =>
		_bindStatus[bind.Id] = new BindStatusView(bind.Id, suspended, outcome, reason);

	public IReadOnlyList<BindStatusView> BindStatus => [.. _bindStatus.Values];

	private string[] Managed =>
		[.. world.Binds.Where(bind => bind.HoldsOnManualAction).SelectMany(BindRules.HoldKeys).Distinct(StringComparer.OrdinalIgnoreCase)];

	/// Evaluates composite inputs first and writes back one reading shared by binds, warnings and the model.
	/// Returns whether anything moved, which is what tells the tick to re-decide the binds
	private bool Compose(DateTimeOffset now)
	{
		TimeSpan fallback = settings.Seconds(SettingKey.MotionTimeoutSeconds);
		var moved = false;
		IReadOnlyList<Composite> composites = world.Composites;
		var live = composites.Select(composite => composite.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (string stale in _composed.Keys.Where(id => !live.Contains(id)).ToArray())
		{
			_composed.Remove(stale);
			moved = true;
		}

		foreach (Composite composite in CompositeRules.InOrder(composites))
		{
			var previous = _composed.GetValueOrDefault(composite.Id);
			Fabric.CompositeState was = previous.Definition == composite ? previous.State : default;
			TimeSpan hold = composite.HoldSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : fallback;

			Fabric.CompositeState state = CompositeRules.Evaluate(composite, was, hold, now, world.Read);
			_composed[composite.Id] = (composite, state);

			effects.Compute(composite.Id, state.High ? 1 : 0);

			if (state.High != previous.State.High || previous.Definition != composite) moved = true;

			// Motion schedules follow a new report of presence, including another PIR pulse during a
			// hold. An unrelated composite (temperature, for example) must never report a person.
			if (composite.Id.Equals(SensorIds.Presence, StringComparison.OrdinalIgnoreCase)
				&& state.Opening && !was.Opening)
				effects.Publish(new MotionDetected(now));
		}

		if (moved) effects.Publish(new CompositeReadingsChanged(now));
		return moved;
	}

	/// The presence composite supplies the house's current motion state.
	private bool MotionActive() => _composed.GetValueOrDefault(SensorIds.Presence).State.High;

	private DateTimeOffset? LastMotionAt => _composed.GetValueOrDefault(SensorIds.Presence).State.OpenedAt;

	private bool Due(ref DateTimeOffset? deadline, DateTimeOffset now)
	{
		lock (_gate)
		{
			if (!deadline.HasValue || deadline.Value > now) return false;
			deadline = null;
			return true;
		}
	}

	public void Record(string subject, string outcome, string reason)
	{
		_decisions.Enqueue(new DecisionRecord(DateTimeOffset.Now, subject, outcome, reason));
		while (_decisions.Count > DecisionHistory) _decisions.TryDequeue(out _);
	}

	// ---------- projection ----------

	public string LastDecision => _lastDecision;

	public AutomationView View()
	{
		DateTimeOffset now = DateTimeOffset.Now;
		bool enabled = Enabled;

		lock (_evaluateGate)
		lock (_gate)
		{
			DateTimeOffset? holdingUntil = null;
			foreach (DateTimeOffset until in _overrides.Values)
				if (until > now && (holdingUntil is null || until > holdingUntil)) holdingUntil = until;

			AutomationStatus status = !enabled
				? AutomationStatus.Off
				: holdingUntil.HasValue || world.DesktopBusy ? AutomationStatus.Holding
				: world.Binds.Any(bind => bind.Enabled) ? AutomationStatus.Active : AutomationStatus.Idle;

			return new AutomationView(
				enabled,
				status,
				Context,
				sleep.Active,
				sleep.Until,
				sleep.HoldActive(now),
				sleep.HoldUntil,
				sleep.EntryDueAt,
				holdingUntil,
				world.DesktopBusy,
				MotionActive(),
				LastMotionAt,
				world.WarningActive,
				world.SourcesOnline,
				world.CriticalSourcesOnline);
		}
	}

	/// Drops every active hold and hands control back to automation
	public void ReleaseHolds(string reason, bool evaluate = true)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		List<string> released;

		lock (_gate)
		{
			released = [.. _overrides.Where(entry => entry.Value > now).Select(entry => entry.Key)];
			_overrides.Clear();
		}

		foreach (string device in released)
		{
			effects.Publish(new DeviceHoldChanged(device, null, now));
			effects.Notify(NotificationSource.Automation, "Automation resumed", $"hold:{device}", reason: reason);
		}

		if (released.Count > 0)
		{
			Record("automation", "resumed", reason);
		}

		if (evaluate) Evaluate();
	}
}
