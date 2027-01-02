using System.Collections.Concurrent;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Services;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

/// Process supervision, cached structured journals, and unexpected-stop health notifications
public sealed class ServiceControlService(
	IServiceSupervisor supervisor,
	IEventBus bus,
	Lazy<NotificationService>? notifications = null) : IDisposable
{
	private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan JournalCacheFor = TimeSpan.FromSeconds(8);
	private static readonly TimeSpan TransitionPoll = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan TransitionWindow = TimeSpan.FromMinutes(5);
	private readonly SemaphoreSlim _gate = new(1, 1);
	private readonly SemaphoreSlim _journalGate = new(1, 1);
	private readonly ConcurrentDictionary<ServiceId, CancellationTokenSource> _watchers = new();
	private readonly Lock _healthGate = new();
	private readonly Dictionary<ServiceId, bool> _observedRunning = [];
	private readonly HashSet<ServiceId> _intentionalStops = [];
	private readonly HashSet<ServiceId> _alertedDown = [];

	private IReadOnlyList<ServiceView>? _cached;
	private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
	private IReadOnlyList<JournalEntry>? _cachedAllJournals;
	private DateTimeOffset _cachedAllJournalsAt = DateTimeOffset.MinValue;
	private int _cachedAllJournalsLines;

	public async Task<IReadOnlyList<ServiceView>> All(CancellationToken token = default)
	{
		if (Fresh(out IReadOnlyList<ServiceView>? cached)) return cached!;

		await _gate.WaitAsync(token);
		try
		{
			if (Fresh(out cached)) return cached!;

			ServiceId[] services = Enum.GetValues<ServiceId>();
			bool[] running = await Task.WhenAll(services.Select(service => supervisor.IsRunning(service, token)));

			_cached = [.. services.Select((service, index) => new ServiceView(service, running[index]))];
			_cachedAt = DateTimeOffset.Now;
			EvaluateHealth(_cached);
			return _cached;
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task<bool> IsRunning(ServiceId service, CancellationToken token = default) => await supervisor.IsRunning(service, token);

	public async Task<Result<string>> Control(ServiceId service, ServiceAction action, CancellationToken token = default)
	{
		if (!Enum.IsDefined(action)) return Result.Fail<string>($"Unknown service action '{action}'");

		_cachedAt = DateTimeOffset.MinValue;
		_cachedAllJournalsAt = DateTimeOffset.MinValue;

		lock (_healthGate)
		{
			if (action == ServiceAction.Stop) _intentionalStops.Add(service);
			else _intentionalStops.Remove(service);
		}

		Result<string> result = await supervisor.Control(service, action, token);
		if (result.IsOk)
		{
			bus.Publish(new ServiceStateChanged(service, action != ServiceAction.Stop, DateTimeOffset.Now));
			if (action == ServiceAction.Stop)
			{
				bool hadAlert;
				lock (_healthGate) hadAlert = _alertedDown.Remove(service);
				if (hadAlert) notifications?.Value.Resolve(NotificationSource.Service, ServiceAlertType(service));
				notifications?.Value.Raise(NotificationSource.Service, $"{service} stopped", NotificationLevel.Info,
					"stopped on request", type: ServiceAlertType(service), category: NotificationCategory.Activity,
					contextRef: $"service:{service}");
			}
			if (service != ServiceId.Kernel) WatchTransition(service, action);
		}

		return result;
	}

	public Task<Result<string>> Journal(ServiceId service, int lines, CancellationToken token = default) =>
		supervisor.Journal(service, lines, token);

	public Task<Result<IReadOnlyList<JournalEntry>>> StructuredJournal(ServiceId service, int lines, CancellationToken token = default) =>
		supervisor.StructuredJournal(service, lines, token);

	/// Cached merged journal across all services (newest first) so Kiosk makes one lightweight call instead of 4 journalctl spawns.
	public async Task<Result<IReadOnlyList<JournalEntry>>> AllStructuredJournals(int lines = 40, CancellationToken token = default)
	{
		int wanted = Math.Clamp(lines, 5, 200);
		if (_cachedAllJournals is { } hit
			&& _cachedAllJournalsLines >= wanted
			&& DateTimeOffset.Now - _cachedAllJournalsAt < JournalCacheFor)
			return Result.Ok<IReadOnlyList<JournalEntry>>([.. hit.Take(wanted)]);

		await _journalGate.WaitAsync(token);
		try
		{
			if (_cachedAllJournals is { } recheck
				&& _cachedAllJournalsLines >= wanted
				&& DateTimeOffset.Now - _cachedAllJournalsAt < JournalCacheFor)
				return Result.Ok<IReadOnlyList<JournalEntry>>([.. recheck.Take(wanted)]);

			ServiceId[] services = Enum.GetValues<ServiceId>();
			int perService = Math.Clamp((wanted / 2) + 5, 10, 80);
			Result<IReadOnlyList<JournalEntry>>[] results =
				await Task.WhenAll(services.Select(service => supervisor.StructuredJournal(service, perService, token)));

			List<JournalEntry> merged = [];
			foreach (Result<IReadOnlyList<JournalEntry>> item in results)
				if (item.IsOk) merged.AddRange(item.Value);

			IReadOnlyList<JournalEntry> ordered =
			[
				.. merged.OrderByDescending(entry => entry.Timestamp ?? DateTimeOffset.MinValue).Take(wanted)
			];
			_cachedAllJournals = ordered;
			_cachedAllJournalsLines = wanted;
			_cachedAllJournalsAt = DateTimeOffset.Now;
			return Result.Ok(ordered);
		}
		finally
		{
			_journalGate.Release();
		}
	}

	private void EvaluateHealth(IReadOnlyList<ServiceView> current)
	{
		List<ServiceId> unexpectedStops = [];
		List<ServiceId> recovered = [];

		lock (_healthGate)
		{
			foreach (ServiceView view in current)
			{
				bool hadPrevious = _observedRunning.TryGetValue(view.Service, out bool wasRunning);
				_observedRunning[view.Service] = view.Running;

				if (view.Running)
				{
					_intentionalStops.Remove(view.Service);
					if (_alertedDown.Remove(view.Service)) recovered.Add(view.Service);
					continue;
				}

				if (hadPrevious && wasRunning
					&& !_intentionalStops.Contains(view.Service)
					&& !_watchers.ContainsKey(view.Service)
					&& _alertedDown.Add(view.Service))
				{
					unexpectedStops.Add(view.Service);
				}
			}
		}

		foreach (ServiceId service in unexpectedStops)
		{
			notifications?.Value.Raise(NotificationSource.Service, $"{service} stopped unexpectedly",
				NotificationLevel.Critical, "systemd unit is no longer active",
				type: ServiceAlertType(service), category: NotificationCategory.System,
				contextRef: $"service:{service}");
		}

		foreach (ServiceId service in recovered)
		{
			notifications?.Value.Resolve(NotificationSource.Service, ServiceAlertType(service),
				$"{service} is running again", "systemd unit recovered",
				contextRef: $"service:{service}");
		}
	}

	private static string ServiceAlertType(ServiceId service) => $"service:{service.ToString().ToLowerInvariant()}";

	/// Non-blocking systemd jobs finish asynchronously (e.g. after ExecStartPre dotnet publish),
	/// so watch the unit until it reaches its target state and push fresh snapshots as it flips.
	private void WatchTransition(ServiceId service, ServiceAction action)
	{
		var cts = new CancellationTokenSource(TransitionWindow);
		if (_watchers.TryGetValue(service, out CancellationTokenSource? previous))
		{
			try { previous.Cancel(); } catch (ObjectDisposedException) { }
		}
		_watchers[service] = cts;

		_ = Task.Run(async () =>
		{
			try
			{
				CancellationToken token = cts.Token;
				await Task.Delay(TimeSpan.FromMilliseconds(500), token);

				bool? last = null;
				bool seenDown = false;
				while (!token.IsCancellationRequested)
				{
					bool running = await supervisor.IsRunning(service, token);
					if (!running) seenDown = true;

					if (last != running)
					{
						last = running;
						_cachedAt = DateTimeOffset.MinValue;
						_cachedAllJournalsAt = DateTimeOffset.MinValue;
						bus.Publish(new ServiceStateChanged(service, running, DateTimeOffset.Now));
					}

					bool settled = action switch
					{
						ServiceAction.Start => running,
						ServiceAction.Stop => !running,
						ServiceAction.Restart or ServiceAction.Update => seenDown && running,
						_ => true
					};
					if (settled) break;

					await Task.Delay(TransitionPoll, token);
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch
			{
			}
			finally
			{
				_watchers.TryRemove(new KeyValuePair<ServiceId, CancellationTokenSource>(service, cts));
				cts.Dispose();
			}
		});
	}

	public void Dispose()
	{
		foreach (CancellationTokenSource cts in _watchers.Values)
		{
			try { cts.Cancel(); } catch { }
		}
		_watchers.Clear();
	}

	private bool Fresh(out IReadOnlyList<ServiceView>? cached)
	{
		cached = _cached;
		return cached != null && DateTimeOffset.Now - _cachedAt < CacheFor;
	}
}

/// Periodically checks systemd unit state so unexpected stops are detected even when no dashboard is open.
public sealed class ServiceHealthMonitor(ServiceControlService services) : BackgroundService
{
	private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		using var timer = new PeriodicTimer(Interval);
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				await services.All(stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch
			{
			}

			try { await timer.WaitForNextTickAsync(stoppingToken); }
			catch (OperationCanceledException) { return; }
		}
	}
}
