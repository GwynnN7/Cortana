using System.Collections.Concurrent;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

public sealed class IntegrationHealth(TimeProvider clock)
{
	private static readonly TimeSpan HeartbeatLifetime = TimeSpan.FromSeconds(90);
	private readonly ConcurrentDictionary<CommandSurface, (long Succeeded, long Failed)> _usage = new();
	private readonly ConcurrentDictionary<ServiceId, (BotHeartbeat Health, DateTimeOffset At)> _bots = new();

	public void Visit(CommandSurface surface, bool success)
	{
		if (!Enum.IsDefined(surface)) return;
		_usage.AddOrUpdate(surface, success ? (1, 0) : (0, 1),
			(_, previous) => success ? (previous.Succeeded + 1, previous.Failed) : (previous.Succeeded, previous.Failed + 1));
	}

	public bool Report(CommandSurface surface, BotHeartbeat report)
	{
		ServiceId? service = surface switch
		{
			CommandSurface.Telegram => ServiceId.Telegram,
			CommandSurface.Discord => ServiceId.Discord,
			_ => null
		};

		if (service is null) return false;
		_bots[service.Value] = (report, clock.GetUtcNow());
		return true;
	}

	public IntegrationStatus Status(IReadOnlyList<ServiceView> running)
	{
		var bots = new List<BotHealth>();
		foreach (ServiceId bot in new[] { ServiceId.Telegram, ServiceId.Discord })
		{
			bool active = running.Any(unit => unit.Service == bot && unit.Running);
			var recent = _bots.GetValueOrDefault(bot);
			bool? connected = !active ? false
				: recent.Health is not null && clock.GetUtcNow() - recent.At <= HeartbeatLifetime ? recent.Health.Connected
				: null;
			bots.Add(new BotHealth(bot.ToString(), active, connected, recent.Health?.LastSuccess, recent.Health?.RecentFailures ?? 0));
		}

		return new IntegrationStatus(bots, [.. _usage.OrderBy(entry => entry.Key)
			.Select(entry => new CommandUsage(entry.Key, entry.Value.Succeeded, entry.Value.Failed))]);
	}
}
