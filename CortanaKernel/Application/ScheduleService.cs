using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Scheduling;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public sealed class ScheduleService(
	IScheduleRepository repository,
	DeviceService devices,
	AutomationService automation,
	SettingsService settings,
	ServiceControlService services,
	NotificationService notifications,
	IEventBus bus,
	TimeProvider clock,
	KernelModules? modules = null)
{
	private static readonly TimeSpan MaxSleep = TimeSpan.FromSeconds(30);

	private readonly Lock _gate = new();
	private readonly SemaphoreSlim _wakeup = new(0, 1);
	private Dictionary<string, Schedule> _schedules = new();

	private DateTimeOffset Now => clock.GetUtcNow();
	private TimeZoneInfo Zone => clock.LocalTimeZone;

	public IReadOnlyList<Schedule> All() => [.. Views().Select(view => view.Schedule)];

	public IReadOnlyList<ScheduleView> Views()
	{
		lock (_gate) return [.. _schedules.Values.Select(View).OrderBy(view => view.NextRun ?? DateTimeOffset.MaxValue)];
	}

	public ScheduleView View(Schedule schedule) => new(schedule, ScheduleTiming.NextRun(schedule, Now, Zone));

	public Schedule? Get(string id)
	{
		lock (_gate) return _schedules.GetValueOrDefault(id);
	}

	public Result<Schedule> Create(CreateScheduleRequest request)
	{
		if (string.IsNullOrWhiteSpace(request.Name)) return Result.Fail<Schedule>("A schedule needs a name");

		if (request.Trigger == ScheduleTrigger.Once && request.At == null) return Result.Fail<Schedule>("A Once trigger needs a moment in time");
		if (request.Trigger == ScheduleTrigger.Interval && request.IntervalSeconds < 10) return Result.Fail<Schedule>("An Interval trigger needs at least 10 seconds");
		if (request.Trigger == ScheduleTrigger.Weekly && request.Day == null) return Result.Fail<Schedule>("A Weekly trigger needs a day");
		if (request.Trigger == ScheduleTrigger.Event && request.Event == null) return Result.Fail<Schedule>("An Event trigger needs an event");

		Result<ScheduleAction> action = BuildAction(request.ActionType, request.Target, request.Value);
		if (!action.IsOk) return Result.Fail<Schedule>(action.Error);

		var schedule = new Schedule
		{
			Id = Guid.NewGuid().ToString("N")[..12],
			Name = request.Name.Trim(),
			Trigger = request.Trigger,
			Action = action.Value,
			At = request.At,
			IntervalSeconds = request.IntervalSeconds,
			Hour = Math.Clamp(request.Hour, 0, 23),
			Minute = Math.Clamp(request.Minute, 0, 59),
			Day = request.Day,
			Event = request.Event,
			RunOnce = request.RunOnce,
			MinimumIntervalSeconds = Math.Max(0, request.MinimumIntervalSeconds),
			Owner = request.Owner,
			CreatedAt = Now
		};

		lock (_gate)
		{
			if (!Save(schedule.Id, schedule)) return Result.Fail<Schedule>("Could not save schedule");
		}

		Wake();
		return Result.Ok(schedule);
	}

	public Result<string> Delete(string id)
	{
		lock (_gate)
		{
			if (!_schedules.ContainsKey(id)) return Result.Fail<string>($"Schedule '{id}' not found");
			if (!Save(id, null)) return Result.Fail<string>("Could not delete schedule");
		}

		Wake();
		return Result.Ok($"Schedule '{id}' deleted");
	}

	public Result<Schedule> SetEnabled(string id, bool enabled)
	{
		lock (_gate)
		{
			if (!_schedules.TryGetValue(id, out Schedule? schedule)) return Result.Fail<Schedule>($"Schedule '{id}' not found");
			if (schedule.Enabled == enabled) return Result.Ok(schedule);

			Schedule updated = schedule with { Enabled = enabled, EnabledAt = enabled ? Now : schedule.EnabledAt };
			if (!Save(id, updated)) return Result.Fail<Schedule>("Could not save schedule");
			Wake();
			return Result.Ok(updated);
		}
	}

	public Task<Result<string>> RunNow(string id) => RunSchedule(id, CancellationToken.None);

	internal async Task<Result<string>> RunSchedule(string id, CancellationToken token)
	{
		Schedule claimed;
		lock (_gate)
		{
			token.ThrowIfCancellationRequested();
			if (!_schedules.TryGetValue(id, out Schedule? schedule)) return Result.Fail<string>($"Schedule '{id}' not found");
			claimed = Claim(schedule, Now);
			if (!Save(id, claimed)) return Result.Fail<string>("Could not record the schedule run");
		}

		Wake();
		return await Execute(claimed, token);
	}

	private Result<ScheduleAction> BuildAction(ScheduleActionType type, string target, string value)
	{
		switch (type)
		{
			case ScheduleActionType.SwitchDevice:
				if (!devices.Known(target)) return Fail($"Unknown device '{target}'");
				if (!Enum.TryParse(value, true, out SwitchAction _)) return Fail($"Unknown action '{value}'");
				break;

			case ScheduleActionType.SetSleepMode:
			case ScheduleActionType.SetAutomation:
				if (!Enum.TryParse(value, true, out SwitchAction _)) return Fail($"Unknown action '{value}'");
				break;

			case ScheduleActionType.CommandComputer:
				if (!Enum.TryParse(target, true, out ComputerCommand _)) return Fail($"Unknown computer command '{target}'");
				break;

			case ScheduleActionType.CommandRaspberry:
				if (!Enum.TryParse(target, true, out RaspberryCommand _)) return Fail($"Unknown raspberry command '{target}'");
				break;

			case ScheduleActionType.ChangeSetting:
				if (!Enum.TryParse(target, true, out SettingKey _)) return Fail($"Unknown setting '{target}'");
				if (string.IsNullOrWhiteSpace(value)) return Fail("A setting change needs a value");
				break;

			case ScheduleActionType.SendNotification:
				if (string.IsNullOrWhiteSpace(value)) return Fail("A notification needs a message");
				break;

			case ScheduleActionType.ControlService:
				if (!Enum.TryParse(target, true, out ServiceId _)) return Fail($"Unknown service '{target}'");
				if (!Enum.TryParse(value, true, out ServiceAction serviceAction) || !Enum.IsDefined(serviceAction))
					return Fail($"Unknown service action '{value}'");
				break;

			default:
				return Fail($"Unsupported action '{type}'");
		}

		return Result.Ok(new ScheduleAction(type, target, value));
	}

	private static Result<ScheduleAction> Fail(string message) => Result.Fail<ScheduleAction>(message);

	private static string Why(Schedule schedule) => schedule.Trigger switch
	{
		ScheduleTrigger.Event => $"the {schedule.Event} event fired",
		ScheduleTrigger.Once => $"it was due at {schedule.At:dd MMM HH:mm}",
		ScheduleTrigger.Interval => $"its {schedule.IntervalSeconds}s interval elapsed",
		ScheduleTrigger.Daily => $"its daily {schedule.Hour:00}:{schedule.Minute:00} time was reached",
		ScheduleTrigger.Weekly => $"its {schedule.Day} {schedule.Hour:00}:{schedule.Minute:00} time was reached",
		_ => "it was run"
	};

	private async Task<Result<string>> Dispatch(Schedule schedule, CancellationToken token)
	{
		CommandOrigin origin = CommandOrigin.Scheduler;
		ScheduleAction action = schedule.Action;

		switch (action.Type)
		{
			case ScheduleActionType.SwitchDevice:
				return devices.Switch(action.Target, Enum.Parse<SwitchAction>(action.Value, true), origin);

			case ScheduleActionType.CommandComputer:
				return await devices.CommandComputer(Enum.Parse<ComputerCommand>(action.Target, true), action.Value, origin, token);

			case ScheduleActionType.CommandRaspberry:
				return await devices.CommandRaspberry(Enum.Parse<RaspberryCommand>(action.Target, true), action.Value, token);

			case ScheduleActionType.ChangeSetting:
				SettingKey setting = Enum.Parse<SettingKey>(action.Target, true);
				if (modules is not null && ModuleIds.FormerSwitches.TryGetValue(setting, out string? module))
				{
					if (!Enum.TryParse(action.Value, ignoreCase: true, out SwitchAction toggle) || !Enum.IsDefined(toggle))
						return Result.Fail<string>($"{setting} accepts On, Off or Toggle");
					return await modules.Switch(module, toggle, token);
				}
				return settings.Write(setting, action.Value);

			case ScheduleActionType.SendNotification:
				NotificationChannel? channel = Enum.TryParse(action.Target, true, out NotificationChannel parsed) ? parsed : null;
				return notifications.Send(new NotifyRequest(action.Value, NotificationSource.Schedule, NotificationLevel.Warning, channel, schedule.Id,
					Category: NotificationCategory.Message));

			case ScheduleActionType.ControlService:
				return await services.Control(Enum.Parse<ServiceId>(action.Target, true), Enum.Parse<ServiceAction>(action.Value, true), token);

			case ScheduleActionType.SetSleepMode:
				return automation.SetSleepMode(Enum.Parse<SwitchAction>(action.Value, true), origin);

			case ScheduleActionType.SetAutomation:
				return automation.SetAutomation(Enum.Parse<SwitchAction>(action.Value, true), origin);

			default:
				return Result.Fail<string>($"Unsupported action '{action.Type}'");
		}
	}

	private async Task<Result<string>> Execute(Schedule schedule, CancellationToken token = default)
	{
		Result<string> result;
		try
		{
			token.ThrowIfCancellationRequested();
			result = await Dispatch(schedule, token);
		}
		catch (Exception ex)
		{
			result = Result.Fail<string>(ex.Message);
		}

		string outcome = result.Match(value => value, error => $"Failed: {error}");
		if (!result.IsOk || schedule.Action.Type != ScheduleActionType.SendNotification)
			notifications.Raise(NotificationSource.Schedule, $"{schedule.Name}: {outcome}",
				result.IsOk ? NotificationLevel.Info : NotificationLevel.Warning,
				Why(schedule), type: schedule.Id,
				category: result.IsOk ? NotificationCategory.Activity : NotificationCategory.System);

		lock (_gate)
		{
			if (_schedules.TryGetValue(schedule.Id, out Schedule? current) && current.LastRun == schedule.LastRun
				&& !Save(schedule.Id, current with { LastResult = outcome }))
				Log.Error("Schedule", $"Could not save the outcome for '{schedule.Name}'");
		}

		bus.Publish(new ScheduleTriggered(schedule.Id, schedule.Name, outcome, Now));
		return result;
	}

	// ---------- the loop ----------

	internal async Task Run(CancellationToken stoppingToken)
	{
		Load();
		using var computers = bus.Subscribe<ComputerConnectionChanged>(fact =>
			Raise(fact.Connected ? ScheduleEvent.ComputerTurnedOn : ScheduleEvent.ComputerTurnedOff, stoppingToken));
		using var dayNight = bus.Subscribe<TimeContextChanged>(fact =>
			Raise(fact.Context == TimeContext.Night ? ScheduleEvent.NightStarted : ScheduleEvent.MorningStarted, stoppingToken));
		using var sleep = bus.Subscribe<SleepModeChanged>(fact =>
			Raise(fact.Active ? ScheduleEvent.SleepModeStarted : ScheduleEvent.SleepModeEnded, stoppingToken));
		using var motion = bus.Subscribe<MotionDetected>(_ => Raise(ScheduleEvent.MotionDetected, stoppingToken));
		using var warnings = bus.Subscribe<WarningStateChanged>(fact =>
		{
			if (fact.Active) Raise(ScheduleEvent.WarningRaised, stoppingToken);
		});

		while (!stoppingToken.IsCancellationRequested)
		{
			using (KernelModules.Lease? lease = modules?.TryAcquire(ModuleIds.Schedules))
				if (modules is null || lease is not null) await FireDue(stoppingToken);
			await WaitForNext(stoppingToken);
		}
	}

	internal void Load()
	{
		lock (_gate) _schedules = repository.Load().ToDictionary(schedule => schedule.Id);
	}

	private async Task WaitForNext(CancellationToken token)
	{
		DateTimeOffset now = Now;
		DateTimeOffset? next = Views().Select(view => view.NextRun).FirstOrDefault(at => at is not null);
		TimeSpan delay = next is { } due ? due - now : MaxSleep;
		delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, MaxSleep.TotalSeconds));

		using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(token);
		Task wake = _wakeup.WaitAsync(stopWaiting.Token);
		Task timer = Task.Delay(delay, clock, stopWaiting.Token);
		await Task.WhenAny(wake, timer);
		stopWaiting.Cancel();
		try { await Task.WhenAll(wake, timer); }
		catch (OperationCanceledException) when (stopWaiting.IsCancellationRequested) { }
	}

	/// Event schedules share the same durable claim boundary as timer-driven work.
	private void Raise(ScheduleEvent trigger, CancellationToken token)
	{
		_ = Task.Run(async () =>
		{
			using KernelModules.Lease? lease = modules?.TryAcquire(ModuleIds.Schedules);
			if (token.IsCancellationRequested || modules is not null && lease is null) return;
			string[] ids;
			lock (_gate) ids = [.. _schedules.Keys];

			foreach (string id in ids)
			{
				Schedule? claimed;
				lock (_gate)
				{
					if (token.IsCancellationRequested) return;
					DateTimeOffset now = Now;
					if (!_schedules.TryGetValue(id, out Schedule? schedule) || !ScheduleTiming.ShouldFireOnEvent(schedule, trigger, now))
						continue;
					claimed = Claim(schedule, now);
					if (!Save(id, claimed)) continue;
				}

				await Execute(claimed, token);
			}
		});
	}

	private static Schedule Claim(Schedule schedule, DateTimeOffset now, DateTimeOffset? occurrence = null) =>
		schedule with
		{
			LastRun = now,
			LastOccurrence = occurrence ?? schedule.LastOccurrence,
			LastResult = "Claimed",
			Enabled = schedule.Enabled && !(schedule.RunOnce && schedule.Trigger == ScheduleTrigger.Event)
		};

	internal async Task<int> FireDue(CancellationToken token)
	{
		string[] ids;
		lock (_gate) ids = [.. _schedules.Keys];

		int count = 0;
		foreach (string id in ids)
		{
			if (token.IsCancellationRequested) break;
			Schedule? claimed;
			lock (_gate)
			{
				DateTimeOffset now = Now;
				if (!_schedules.TryGetValue(id, out Schedule? current) || ScheduleTiming.Due(current, now, Zone) is not { } occurrence)
					continue;

				if (current.Trigger == ScheduleTrigger.Once && now - occurrence > ScheduleTiming.MissedGrace)
				{
					Save(id, current with { LastRun = now, LastResult = "Missed while offline" });
					continue;
				}

				claimed = Claim(current, now, occurrence);
				if (!Save(id, claimed)) continue;
			}

			await Execute(claimed, token);
			count++;
		}
		return count;
	}

	private void Wake()
	{
		try { _wakeup.Release(); } catch (SemaphoreFullException) { /* already awake */ }
	}

	private bool Save(string id, Schedule? updated)
	{
		List<Schedule> next = [.. _schedules.Values.Where(schedule => schedule.Id != id)];
		if (updated is not null) next.Add(updated);
		if (!repository.Save(next))
		{
			Log.Error("Schedule", $"Could not persist '{id}'");
			return false;
		}

		if (updated is null) _schedules.Remove(id);
		else _schedules[id] = updated;
		return true;
	}
}
