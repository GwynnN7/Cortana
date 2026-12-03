using CortanaKernel.Domain.Ai;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

internal sealed class MemoryMaintenance(MemoryStore memories)
{
	public async Task Run(CancellationToken token)
	{
		using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
		do
		{
			token.ThrowIfCancellationRequested();
			int forgotten = memories.Prune();
			if (forgotten > 0) Log.Write("Memory", $"Removed {forgotten} expired entries");
		}
		while (await timer.WaitForNextTickAsync(token));
	}
}
