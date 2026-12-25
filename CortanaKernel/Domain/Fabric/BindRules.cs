using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Domain.Fabric;

public readonly record struct BindDecision(PowerState? Target, string Reason, bool Suspended = false);

public static class BindRules
{
	public static bool IsCommandBind(Bind bind) =>
		string.IsNullOrWhiteSpace(bind.Device) && (bind.OnAction is not null || bind.OffAction is not null);

	public static string CommandHoldKey(RaspberryCommand command) => $"command:raspberry:{command}";

	public static string CommandHoldKey(ComputerCommand command) => $"command:computer:{command}";

	public static string? ActionHoldKey(ScheduleAction? action) => action?.Type switch
	{
		ScheduleActionType.CommandRaspberry when !string.IsNullOrWhiteSpace(action.Target) => $"command:raspberry:{action.Target.Trim()}",
		ScheduleActionType.CommandComputer when !string.IsNullOrWhiteSpace(action.Target) => $"command:computer:{action.Target.Trim()}",
		ScheduleActionType.SwitchDevice when !string.IsNullOrWhiteSpace(action.Target) => action.Target.Trim(),
		_ => null
	};

	public static IEnumerable<string> HoldKeys(Bind bind)
	{
		if (!IsCommandBind(bind))
		{
			if (!string.IsNullOrWhiteSpace(bind.Device)) yield return bind.Device;
			yield break;
		}

		string? on = ActionHoldKey(bind.OnAction);
		string? off = ActionHoldKey(bind.OffAction);
		if (on is not null) yield return on;
		if (off is not null && !off.Equals(on, StringComparison.OrdinalIgnoreCase)) yield return off;
	}

	public static string DescribeAction(ScheduleAction action)
	{
		string value = action.Value?.Trim() ?? "";
		return action.Type switch
		{
			ScheduleActionType.CommandRaspberry => value.Length == 0 ? $"Raspberry {action.Target}" : $"Raspberry {action.Target} ({value})",
			ScheduleActionType.CommandComputer => value.Length == 0 ? $"Computer {action.Target}" : $"Computer {action.Target} ({value})",
			ScheduleActionType.SwitchDevice => value.Length == 0 ? $"Device {action.Target}" : $"Device {action.Target} → {value}",
			_ => value.Length == 0 ? $"{action.Type} {action.Target}".Trim() : $"{action.Type} {action.Target} → {value}".Trim()
		};
	}

	public static Result<ScheduleAction> ValidateRuleAction(ScheduleAction action, bool allowDevice = false)
	{
		string target = action.Target?.Trim() ?? "";
		string value = action.Value?.Trim() ?? "";

		switch (action.Type)
		{
			case ScheduleActionType.CommandComputer:
				if (!Enum.TryParse(target, true, out ComputerCommand computer) || !Enum.IsDefined(computer))
					return Result.Fail<ScheduleAction>($"Unknown computer command '{target}'");
				return Result.Ok(new ScheduleAction(action.Type, computer.ToString(), value));

			case ScheduleActionType.CommandRaspberry:
				if (!Enum.TryParse(target, true, out RaspberryCommand raspberry) || !Enum.IsDefined(raspberry))
					return Result.Fail<ScheduleAction>($"Unknown raspberry command '{target}'");
				return Result.Ok(new ScheduleAction(action.Type, raspberry.ToString(), value));

			case ScheduleActionType.SwitchDevice when allowDevice:
				if (target.Length == 0)
					return Result.Fail<ScheduleAction>("Choose a device for the action");
				if (!Enum.TryParse(value, true, out SwitchAction sw) || !Enum.IsDefined(sw))
					return Result.Fail<ScheduleAction>($"Unknown device action '{value}'");
				return Result.Ok(new ScheduleAction(action.Type, target, sw.ToString()));

			default:
				return Result.Fail<ScheduleAction>(allowDevice
					? "Choose a Computer command, Raspberry command, or Device switch action"
					: "Choose a Computer or Raspberry command");
		}
	}

	public static bool Holds(Trigger trigger, Reading? reading) =>
		reading is not null && trigger.Kind switch
		{
			TriggerKind.IsTrue => reading.Value >= 0.5,
			TriggerKind.IsFalse => reading.Value < 0.5,
			TriggerKind.Below => trigger.Low is { } low && reading.Value <= low,
			TriggerKind.Above => trigger.High is { } high && reading.Value >= high,
			TriggerKind.Outside => (trigger.Low is { } min && reading.Value < min) || (trigger.High is { } max && reading.Value > max),
			_ => true
		};

	public static BindDecision Decide(Bind bind, bool isOn, Func<string, Reading?> read)
	{
		if (!bind.Enabled) return new BindDecision(null, $"{bind.Id} is disabled");
		if (bind.Triggers.Count == 0) return new BindDecision(null, $"{bind.Id} has no triggers");

		string[] blind = [.. bind.Triggers.Where(trigger => read(trigger.Sensor) is null).Select(trigger => trigger.Sensor)];

		if (blind.Length > 0)
			return new BindDecision(null, $"waiting on {string.Join(" and ", blind.Distinct())}", Suspended: true);

		Trigger[] sustaining = [.. bind.Triggers.Where(trigger => trigger.Sustains)];

		if (sustaining.Length > 0 && !Satisfied(sustaining, bind.Mode, read))
			return new BindDecision(PowerState.Off, Describe(sustaining, bind.Mode, read, holds: false));

		if (isOn) return new BindDecision(PowerState.On, "it is already on and still held");

		return Satisfied(bind.Triggers, bind.Mode, read)
			? new BindDecision(PowerState.On, Describe(bind.Triggers, bind.Mode, read, holds: true))
			: new BindDecision(null, "not every condition to switch it on is met");
	}

	/// Command binds re-arm once non-sustaining triggers clear so one-shot commands can fire again on the next transition
	public static BindDecision DecideCommand(Bind bind, bool wasActive, Func<string, Reading?> read)
	{
		if (!bind.Enabled) return new BindDecision(null, $"{bind.Id} is disabled");
		if (bind.Triggers.Count == 0) return new BindDecision(null, $"{bind.Id} has no triggers");

		string[] blind = [.. bind.Triggers.Where(trigger => read(trigger.Sensor) is null).Select(trigger => trigger.Sensor)];

		if (blind.Length > 0)
			return new BindDecision(null, $"waiting on {string.Join(" and ", blind.Distinct())}", Suspended: true);

		Trigger[] sustaining = [.. bind.Triggers.Where(trigger => trigger.Sustains)];

		if (sustaining.Length > 0 && !Satisfied(sustaining, bind.Mode, read))
			return new BindDecision(PowerState.Off, Describe(sustaining, bind.Mode, read, holds: false));

		if (sustaining.Length == 0 && !Satisfied(bind.Triggers, bind.Mode, read))
			return new BindDecision(PowerState.Off, Describe(bind.Triggers, bind.Mode, read, holds: false));

		if (wasActive) return new BindDecision(PowerState.On, "already active");

		return Satisfied(bind.Triggers, bind.Mode, read)
			? new BindDecision(PowerState.On, Describe(bind.Triggers, bind.Mode, read, holds: true))
			: new BindDecision(null, "not every condition is met");
	}

	private static bool Satisfied(IReadOnlyList<Trigger> triggers, BindMode mode, Func<string, Reading?> read) =>
		mode == BindMode.All
			? triggers.All(trigger => Holds(trigger, read(trigger.Sensor)))
			: triggers.Any(trigger => Holds(trigger, read(trigger.Sensor)));

	private static string Describe(IReadOnlyList<Trigger> triggers, BindMode mode, Func<string, Reading?> read, bool holds)
	{
		IEnumerable<Trigger> relevant = holds
			? triggers.Where(trigger => Holds(trigger, read(trigger.Sensor)))
			: triggers.Where(trigger => !Holds(trigger, read(trigger.Sensor)));

		string[] parts = [.. relevant.Select(trigger => Phrase(trigger, read(trigger.Sensor)))];
		if (parts.Length == 0) return holds ? "every condition is met" : "no condition is met";

		return string.Join(mode == BindMode.All && holds ? " and " : ", ", parts);
	}

	private static string Phrase(Trigger trigger, Reading? reading)
	{
		string value = reading is null ? "no reading" : Units.Number(reading.Value);

		return trigger.Kind switch
		{
			TriggerKind.IsTrue => reading is { Value: >= 0.5 } ? $"{trigger.Sensor} is active" : $"{trigger.Sensor} is not active",
			TriggerKind.IsFalse => reading is { Value: < 0.5 } ? $"{trigger.Sensor} is clear" : $"{trigger.Sensor} is not clear",
			TriggerKind.Below => $"{trigger.Sensor} at {value} against a {Units.Number(trigger.Low ?? 0)} floor",
			TriggerKind.Above => $"{trigger.Sensor} at {value} against a {Units.Number(trigger.High ?? 0)} ceiling",
			TriggerKind.Outside => $"{trigger.Sensor} at {value} is outside its range",
			_ => $"{trigger.Sensor} changed"
		};
	}
}
