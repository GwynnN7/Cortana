using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Domain.Fabric;

public interface IWarningRepository
{
	IReadOnlyList<Warning> Load();
	bool Save(IReadOnlyList<Warning> warnings);
}

public sealed class WarningStore(IWarningRepository repository)
{
	private readonly Lock _gate = new();
	private List<Warning> _warnings = [.. repository.Load()];

	public IReadOnlyList<Warning> All()
	{
		lock (_gate) return [.. _warnings];
	}

	public void Seed(IReadOnlyList<Warning> defaults)
	{
		lock (_gate)
		{
			if (_warnings.Count > 0) return;

			Commit([.. defaults]);
		}
	}

	public Result<Warning> Restore(string id, IReadOnlyList<Warning> defaults)
	{
		if (defaults.FirstOrDefault(warning => warning.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } shipped)
			return Result.Fail<Warning>($"'{id}' is not one of the shipped warnings");

		lock (_gate)
		{
			Warning? current = _warnings.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
			return Save(shipped with { Enabled = current?.Enabled ?? shipped.Enabled, Level = current?.Level ?? shipped.Level });
		}
	}

	public IReadOnlyList<string> Adrift(IReadOnlyList<Warning> defaults)
	{
		lock (_gate)
			return
			[
				.. defaults
					.Where(shipped => _warnings.FirstOrDefault(warning => warning.Id.Equals(shipped.Id, StringComparison.OrdinalIgnoreCase))
						is not { } stored || !stored.Triggers.SequenceEqual(shipped.Triggers))
					.Select(shipped => shipped.Id)
			];
	}

	public Result<Warning> Save(Warning warning)
	{
		if (string.IsNullOrWhiteSpace(warning.Id)) return Result.Fail<Warning>("A warning needs an id");
		if (warning.Triggers is not { Count: > 0 }) return Result.Fail<Warning>("A warning needs at least one trigger");
		if (!Enum.IsDefined(warning.Level)) return Result.Fail<Warning>("Choose Info, Warning, or Critical");

		ScheduleAction? onFire = null;
		if (warning.OnFire is { } rawFire)
		{
			Result<ScheduleAction> validated = BindRules.ValidateRuleAction(rawFire, allowDevice: true);
			if (!validated.IsOk) return Result.Fail<Warning>(validated.Error);
			onFire = validated.Value;
		}

		ScheduleAction? onClear = null;
		if (warning.OnClear is { } rawClear)
		{
			Result<ScheduleAction> validated = BindRules.ValidateRuleAction(rawClear, allowDevice: true);
			if (!validated.IsOk) return Result.Fail<Warning>(validated.Error);
			onClear = validated.Value;
		}

		warning = warning with { OnFire = onFire, OnClear = onClear };

		lock (_gate)
		{
			List<Warning> next = [.. _warnings.Where(entry => !entry.Id.Equals(warning.Id, StringComparison.OrdinalIgnoreCase)), warning];
			return Commit(next) ? Result.Ok(warning) : Result.Fail<Warning>("Could not save warnings");
		}
	}

	public Result<Warning> SetLevel(string id, NotificationLevel level)
	{
		if (!Enum.IsDefined(level)) return Result.Fail<Warning>("Choose Info, Warning, or Critical");

		lock (_gate)
		{
			int index = _warnings.FindIndex(warning => warning.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
			if (index < 0) return Result.Fail<Warning>($"No warning with id '{id}'");

			Warning current = _warnings[index];
			if (current.Level == level) return Result.Ok(current);

			Warning updated = current with { Level = level };
			List<Warning> next = [.. _warnings];
			next[index] = updated;
			return Commit(next) ? Result.Ok(updated) : Result.Fail<Warning>("Could not save warnings");
		}
	}

	public Result<IReadOnlyList<string>> Purge(string sensor, string? device = null)
	{
		var touched = new List<string>();

		lock (_gate)
		{
			var next = new List<Warning>(_warnings);
			foreach (Warning warning in _warnings)
			{
				Trigger[] kept = [.. warning.Triggers.Where(trigger => !trigger.Sensor.Equals(sensor, StringComparison.OrdinalIgnoreCase))];
				bool dropFire = device is not null && warning.OnFire is { Type: ScheduleActionType.SwitchDevice } fire
					&& fire.Target.Equals(device, StringComparison.OrdinalIgnoreCase);
				bool dropClear = device is not null && warning.OnClear is { Type: ScheduleActionType.SwitchDevice } clear
					&& clear.Target.Equals(device, StringComparison.OrdinalIgnoreCase);

				if (kept.Length == warning.Triggers.Count && !dropFire && !dropClear) continue;

				next.Remove(warning);

				if (kept.Length == 0)
				{
					touched.Add($"{warning.Id} removed, it had no other trigger");
					continue;
				}

				next.Add(warning with
				{
					Triggers = kept,
					OnFire = dropFire ? null : warning.OnFire,
					OnClear = dropClear ? null : warning.OnClear
				});
				if (kept.Length != warning.Triggers.Count) touched.Add($"{warning.Id} lost its {sensor} trigger");
				if (dropFire || dropClear) touched.Add($"{warning.Id} lost its {device} action");
			}

			if (touched.Count > 0 && !Commit(next))
				return Result.Fail<IReadOnlyList<string>>("Could not save cleanup of warnings");
		}

		return Result.Ok<IReadOnlyList<string>>(touched);
	}

	public Result<string> Delete(string id)
	{
		lock (_gate)
		{
			List<Warning> next = [.. _warnings.Where(entry => !entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase))];
			if (next.Count == _warnings.Count) return Result.Fail<string>($"No warning with id '{id}'");
			return Commit(next) ? Result.Ok("Deleted") : Result.Fail<string>("Could not save warnings");
		}
	}

	private bool Commit(List<Warning> next)
	{
		if (!repository.Save(next)) return false;
		_warnings = next;
		return true;
	}
}

public static class WarningRules
{
	public const double FireMargin = 1.15;
	public const double ClearMargin = 0.9;

	/// Every sustaining trigger has to hold, and then any one of the rest has to be breached
	public static bool Fires(Warning warning, Func<string, Reading?> read)
	{
		Trigger[] gates = [.. warning.Triggers.Where(trigger => trigger.Sustains)];
		Trigger[] raisers = [.. warning.Triggers.Where(trigger => !trigger.Sustains)];

		if (gates.Any(trigger => !Breached(trigger, read(trigger.Sensor), FireMargin))) return false;

		return raisers.Length > 0
			? raisers.Any(trigger => Breached(trigger, read(trigger.Sensor), FireMargin))
			: gates.Length > 0;
	}

	public static bool Clears(Warning warning, Func<string, Reading?> read)
	{
		Trigger[] gates = [.. warning.Triggers.Where(trigger => trigger.Sustains)];
		if (gates.Any(trigger => !Breached(trigger, read(trigger.Sensor), ClearMargin))) return true;

		return warning.Triggers.Where(trigger => !trigger.Sustains)
			.All(trigger => !Breached(trigger, read(trigger.Sensor), ClearMargin));
	}

	public static string Explain(Warning warning, Func<string, Reading?> read, Func<string, VirtualSensor?> describe)
	{
		string[] parts =
		[
			.. warning.Triggers.Select(trigger =>
			{
				VirtualSensor? sensor = describe(trigger.Sensor);
				string name = sensor?.Name ?? trigger.Sensor;
				string unit = sensor?.Unit ?? "";
				string value = read(trigger.Sensor) is { } reading ? Units.Number(reading.Value) : "no reading";

				if (trigger.Kind is TriggerKind.IsTrue or TriggerKind.IsFalse)
					return $"{name} is {(read(trigger.Sensor) is { Value: >= 0.5 } ? "true" : "false")}";

				double limit = trigger.High ?? trigger.Low ?? 0;
				return $"{name} {value}{unit} against {Units.Number(limit)}{unit}";
			})
		];

		return string.Join(", ", parts);
	}

	/// The margin only makes sense for a threshold. A boolean is simply true or it is not
	private static bool Breached(Trigger trigger, Reading? reading, double margin)
	{
		if (reading is null) return false;

		return trigger.Kind switch
		{
			TriggerKind.IsTrue => reading.Value >= 0.5,
			TriggerKind.IsFalse => reading.Value < 0.5,
			TriggerKind.Above => trigger.High is { } high && reading.Value >= high * margin,
			TriggerKind.Below => trigger.Low is { } low && reading.Value <= low * (2 - margin),
			TriggerKind.Outside => (trigger.Low is { } min && reading.Value <= min * (2 - margin))
				|| (trigger.High is { } max && reading.Value >= max * margin),
			_ => false
		};
	}
}

public sealed class WarningState
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, DateTimeOffset> _active = new(StringComparer.OrdinalIgnoreCase);

	public bool Any
	{
		get { lock (_gate) return _active.Count > 0; }
	}

	public bool IsActive(string warning)
	{
		lock (_gate) return _active.ContainsKey(warning);
	}

	public DateTimeOffset? Since(string warning)
	{
		lock (_gate) return _active.TryGetValue(warning, out DateTimeOffset at) ? at : null;
	}

	public void Raise(string warning, DateTimeOffset at)
	{
		lock (_gate) _active[warning] = at;
	}

	public void Clear(string warning)
	{
		lock (_gate) _active.Remove(warning);
	}

	public void ClearAll()
	{
		lock (_gate) _active.Clear();
	}
}
