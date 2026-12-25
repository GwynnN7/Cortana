using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Fabric;

public interface IBindRepository
{
	IReadOnlyList<Bind> Load();
	bool Save(IReadOnlyList<Bind> binds);
}

public sealed class BindStore(IBindRepository repository)
{
	private readonly Lock _gate = new();
	private List<Bind> _binds = [.. repository.Load()];

	public IReadOnlyList<Bind> All()
	{
		lock (_gate) return [.. _binds];
	}

	public IReadOnlyList<Bind> For(string device)
	{
		lock (_gate) return [.. _binds.Where(bind => bind.Device.Equals(device, StringComparison.OrdinalIgnoreCase))];
	}

	public bool Holds(string key)
	{
		lock (_gate)
			return _binds.Any(bind => bind.Enabled && bind.HoldsOnManualAction
				&& BindRules.HoldKeys(bind).Any(target => target.Equals(key, StringComparison.OrdinalIgnoreCase)));
	}

	/// Shipped contents are never migrated onto a live install, so restoring one is an explicit act
	public Result<Bind> Restore(string id, IReadOnlyList<Bind> defaults)
	{
		if (defaults.FirstOrDefault(bind => bind.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } shipped)
			return Result.Fail<Bind>($"'{id}' is not one of the shipped binds");

		lock (_gate)
		{
			bool enabled = _binds.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Enabled ?? true;
			return Save(shipped with { Enabled = enabled });
		}
	}

	/// Which shipped binds are missing or differ from what is stored
	public IReadOnlyList<string> Adrift(IReadOnlyList<Bind> defaults)
	{
		lock (_gate)
			return
			[
				.. defaults
					.Where(shipped => _binds.FirstOrDefault(bind => bind.Id.Equals(shipped.Id, StringComparison.OrdinalIgnoreCase))
						is not { } stored || !stored.Triggers.SequenceEqual(shipped.Triggers))
					.Select(shipped => shipped.Id)
			];
	}

	public Result<Bind> Save(Bind bind)
	{
		if (string.IsNullOrWhiteSpace(bind.Id)) return Result.Fail<Bind>("A bind needs an id");
		if (bind.Triggers is not { Count: > 0 }) return Result.Fail<Bind>("A bind needs at least one trigger");

		string device = bind.Device?.Trim() ?? "";
		bool hasCommands = bind.OnAction is not null || bind.OffAction is not null;
		if (device.Length > 0 && hasCommands)
			return Result.Fail<Bind>("Choose either a device or command actions, not both");
		if (device.Length == 0 && !hasCommands)
			return Result.Fail<Bind>("A bind needs a device or at least one command action");

		ScheduleAction? onAction = null;
		if (bind.OnAction is { } rawOn)
		{
			Result<ScheduleAction> validated = BindRules.ValidateRuleAction(rawOn, allowDevice: false);
			if (!validated.IsOk) return Result.Fail<Bind>(validated.Error);
			onAction = validated.Value;
		}

		ScheduleAction? offAction = null;
		if (bind.OffAction is { } rawOff)
		{
			Result<ScheduleAction> validated = BindRules.ValidateRuleAction(rawOff, allowDevice: false);
			if (!validated.IsOk) return Result.Fail<Bind>(validated.Error);
			offAction = validated.Value;
		}

		bind = bind with { Device = device, OnAction = onAction, OffAction = offAction };

		lock (_gate)
		{
			var next = new List<Bind>(_binds);
			int index = next.FindIndex(entry => entry.Id.Equals(bind.Id, StringComparison.OrdinalIgnoreCase));
			if (index >= 0) next[index] = bind;
			else next.Add(bind);
			return Commit(next) ? Result.Ok(bind) : Result.Fail<Bind>("Could not save binds");
		}
	}

	public Result<IReadOnlyList<string>> Purge(string device, string sensor)
	{
		var touched = new List<string>();

		lock (_gate)
		{
			var next = new List<Bind>(_binds);
			foreach (Bind bind in _binds)
			{
				if (!BindRules.IsCommandBind(bind) && bind.Device.Equals(device, StringComparison.OrdinalIgnoreCase))
				{
					next.Remove(bind);
					touched.Add($"{bind.Id} removed with its device");
					continue;
				}

				Trigger[] kept = [.. bind.Triggers.Where(trigger => !trigger.Sensor.Equals(sensor, StringComparison.OrdinalIgnoreCase))];
				if (kept.Length == bind.Triggers.Count) continue;

				next.Remove(bind);

				if (kept.Length == 0)
				{
					touched.Add($"{bind.Id} removed, it had no other trigger");
					continue;
				}

				next.Add(bind with { Triggers = kept });
				touched.Add($"{bind.Id} lost its {sensor} trigger");
			}

			if (touched.Count > 0 && !Commit(next))
				return Result.Fail<IReadOnlyList<string>>("Could not save cleanup of binds");
		}

		return Result.Ok<IReadOnlyList<string>>(touched);
	}

	public Result<string> Delete(string id)
	{
		lock (_gate)
		{
			List<Bind> next = [.. _binds.Where(entry => !entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase))];
			if (next.Count == _binds.Count) return Result.Fail<string>($"No bind with id '{id}'");
			return Commit(next) ? Result.Ok("Deleted") : Result.Fail<string>("Could not save binds");
		}
	}

	private bool Commit(List<Bind> next)
	{
		if (!repository.Save(next)) return false;
		_binds = next;
		return true;
	}
}
