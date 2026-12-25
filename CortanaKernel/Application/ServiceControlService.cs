using System.Collections.Concurrent;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Services;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

/// Process supervision
public sealed class ServiceControlService(IServiceSupervisor supervisor, IEventBus bus) : IDisposable
{
	private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan TransitionPoll = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan TransitionWindow = TimeSpan.FromMinutes(5);
	private readonly SemaphoreSlim _gate = new(1, 1);
	private readonly ConcurrentDictionary<ServiceId, CancellationTokenSource> _watchers = new();

	private IReadOnlyList<ServiceView>? _cached;
	private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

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

		Result<string> result = await supervisor.Control(service, action, token);
		if (result.IsOk)
		{
			bus.Publish(new ServiceStateChanged(service, action != ServiceAction.Stop, DateTimeOffset.Now));
			if (service != ServiceId.Kernel) WatchTransition(service, action);
		}

		return result;
	}

	public Task<Result<string>> Journal(ServiceId service, int lines, CancellationToken token = default) =>
		supervisor.Journal(service, lines, token);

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
