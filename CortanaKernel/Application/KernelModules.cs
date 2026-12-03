using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public interface IKernelModule
{
	string Id { get; }
	string Name { get; }
	string Purpose { get; }
	bool EnabledByDefault { get; }
	IReadOnlyList<string> Dependencies => [];
	Task? Completion => null;
	Task StartAsync(CancellationToken lifetime);
	Task StopAsync();
}

public interface IModuleSettingsRepository
{
	Dictionary<string, bool> Load();
	bool Save(Dictionary<string, bool> enabled);
}

public sealed class KernelModules : IHostedService
{
	private readonly IModuleSettingsRepository _settings;
	private readonly StateBroadcaster _state;
	private readonly Dictionary<string, Entry> _modules;
	private readonly Dictionary<string, bool> _enabled;
	private readonly SemaphoreSlim _transitions = new(1);
	private bool _stopping;

	public KernelModules(IEnumerable<IKernelModule> modules, IModuleSettingsRepository settings, StateBroadcaster state)
	{
		_settings = settings;
		_state = state;
		_enabled = new(settings.Load(), StringComparer.OrdinalIgnoreCase);
		_modules = modules.ToDictionary(module => module.Id,
			module => new Entry(module, _enabled.GetValueOrDefault(module.Id, module.EnabledByDefault)), StringComparer.OrdinalIgnoreCase);
	}

	public IReadOnlyList<ModuleStatus> All()
	{
		Dictionary<string, ModuleStatus> current = _modules.ToDictionary(entry => entry.Key, entry => entry.Value.Status, _modules.Comparer);
		return [.. _modules.Values.Select(entry => current[entry.Module.Id] with
		{
			UnavailableDependencies = [.. entry.Module.Dependencies.Where(id => current.GetValueOrDefault(id)?.State != ModuleState.Enabled)]
		})];
	}
	public bool IsEnabled(string id) => _modules.TryGetValue(id, out Entry? entry) && entry.Status.State == ModuleState.Enabled;
	public Lease? TryAcquire(string id) => _modules.TryGetValue(id, out Entry? entry) ? entry.TryAcquire() : null;

	public async Task StartAsync(CancellationToken cancellationToken)
	{
		await _transitions.WaitAsync(cancellationToken);
		try
		{
			foreach (Entry entry in _modules.Values)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (entry.Status.ConfiguredEnabled && entry.Lifetime is null) await Start(entry);
			}
		}
		finally { _transitions.Release(); }
	}

	public async Task StopAsync(CancellationToken cancellationToken)
	{
		await _transitions.WaitAsync(cancellationToken);
		try
		{
			_stopping = true;
			foreach (Entry entry in _modules.Values.Reverse())
				if (entry.Lifetime is not null) await Stop(entry);
		}
		finally { _transitions.Release(); }
	}

	public async Task<Result<string>> Switch(string id, SwitchAction action, CancellationToken token)
	{
		if (!_modules.TryGetValue(id, out Entry? entry)) return Result.Fail<string>($"Unknown module '{id}'");
		if (!Enum.IsDefined(action)) return Result.Fail<string>("Invalid module switch action");

		await _transitions.WaitAsync(token);
		try
		{
			if (_stopping) return Result.Fail<string>("The Kernel is stopping");
			ModuleStatus current = entry.Status;
			bool enabled = action == SwitchAction.Toggle ? current.State != ModuleState.Enabled : action == SwitchAction.On;
			if (!_enabled.ContainsKey(entry.Module.Id) || enabled != current.ConfiguredEnabled)
			{
				var requested = new Dictionary<string, bool>(_enabled, _enabled.Comparer) { [entry.Module.Id] = enabled };
				if (!_settings.Save(requested)) return Result.Fail<string>("Could not save module settings");
				_enabled[entry.Module.Id] = enabled;
				entry.Status = current with { ConfiguredEnabled = enabled };
			}

			// Once the setting is saved, finish the transition even if the caller disconnects.
			if (enabled && current.State != ModuleState.Enabled)
			{
				if (entry.Lifetime is not null && !await Stop(entry)) return Result.Fail<string>(entry.Status.Detail);
				await Start(entry);
			}
			else if (!enabled && current.State != ModuleState.Disabled)
				await Stop(entry);

			return entry.Status.State == ModuleState.Failed
				? Result.Fail<string>(entry.Status.Detail)
				: Result.Ok($"{entry.Module.Name} is {(enabled ? "on" : "off")}");
		}
		finally { _transitions.Release(); }
	}

	private async Task Start(Entry entry)
	{
		SetState(entry, ModuleState.Starting, "Starting");
		var lifetime = new CancellationTokenSource();
		entry.Lifetime = lifetime;
		try
		{
			await entry.Module.StartAsync(lifetime.Token);
			SetState(entry, ModuleState.Enabled, "Enabled");
			if (entry.Module.Completion is { } worker) _ = ObserveWorker(entry, lifetime, worker);
		}
		catch (Exception ex)
		{
			Log.Error("Modules", $"Could not start {entry.Module.Id}: {ex.Message}");
			await Stop(entry);
			SetState(entry, ModuleState.Failed, $"Could not start {entry.Module.Name}");
		}
	}

	private async Task ObserveWorker(Entry entry, CancellationTokenSource lifetime, Task worker)
	{
		string reason;
		try
		{
			await worker;
			reason = "the worker exited unexpectedly";
		}
		catch (Exception ex) { reason = ex.Message; }
		if (lifetime.IsCancellationRequested) return;

		await _transitions.WaitAsync();
		try
		{
			if (!ReferenceEquals(entry.Lifetime, lifetime) || lifetime.IsCancellationRequested) return;
			Log.Error("Modules", $"{entry.Module.Id} stopped running: {reason}");
			await Stop(entry);
			SetState(entry, ModuleState.Failed, $"{entry.Module.Name} stopped running");
		}
		finally { _transitions.Release(); }
	}

	private async Task<bool> Stop(Entry entry)
	{
		SetState(entry, ModuleState.Stopping, "Stopping");
		try
		{
			if (entry.Lifetime is { } lifetime)
			{
				try { await lifetime.CancelAsync(); }
				finally
				{
					await entry.Drain();
					await entry.Module.StopAsync();
					lifetime.Dispose();
					entry.Lifetime = null;
				}
			}
			SetState(entry, ModuleState.Disabled, "Disabled");
			return true;
		}
		catch (Exception ex)
		{
			Log.Error("Modules", $"Could not stop {entry.Module.Id}: {ex.Message}");
			SetState(entry, ModuleState.Failed, $"Could not stop {entry.Module.Name}");
			return false;
		}
	}

	private void SetState(Entry entry, ModuleState state, string detail)
	{
		entry.Status = entry.Status with { State = state, Detail = detail };
		_state.Touch();
	}

	private sealed class Entry(IKernelModule module, bool enabled)
	{
		private readonly Lock _gate = new();
		private int _users;
		private TaskCompletionSource? _drained;

		public IKernelModule Module { get; } = module;
		public volatile ModuleStatus Status = new(module.Id, module.Name, module.Purpose, enabled, ModuleState.Disabled, "Disabled", []);
		public CancellationTokenSource? Lifetime { get; set; }

		public Lease? TryAcquire()
		{
			lock (_gate)
			{
				if (Status.State != ModuleState.Enabled) return null;
				_users++;
				return new Lease(Lifetime!.Token, Release);
			}
		}

		public Task Drain()
		{
			lock (_gate)
			{
				if (_users == 0) return Task.CompletedTask;
				return (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
			}
		}

		private void Release()
		{
			lock (_gate)
			{
				if (--_users != 0) return;
				_drained?.SetResult();
				_drained = null;
			}
		}
	}

	public sealed class Lease(CancellationToken token, Action release) : IDisposable
	{
		private Action? _release = release;
		public CancellationToken Token { get; } = token;
		public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
	}
}
