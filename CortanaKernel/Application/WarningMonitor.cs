using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;

namespace CortanaKernel.Application;

internal sealed class WarningMonitor(SensorService sensors, WarningStore rules, WarningState state, IEventBus bus, KernelModules modules)
{
	public async Task Run(CancellationToken token)
	{
		var gate = new Lock();
		void Evaluate(DateTimeOffset at)
		{
			using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Warnings);
			if (lease is null || token.IsCancellationRequested || !modules.IsEnabled(ModuleIds.Fabric)) return;
			lock (gate)
				if (!lease.Token.IsCancellationRequested && !token.IsCancellationRequested) sensors.EvaluateWarnings(at);
		}

		rules.Seed(FabricDefaults.Warnings);
		try
		{
			using var readings = bus.Subscribe<SensorReadingReceived>(fact => Evaluate(fact.At));
			using var composites = bus.Subscribe<CompositeReadingsChanged>(fact => Evaluate(fact.At));
			using var availability = bus.Subscribe<SensorAvailabilityChanged>(fact =>
			{
				if (modules.IsEnabled(ModuleIds.Fabric)) Evaluate(fact.At);
				else lock (gate) state.ClearAll();
			});
			await Task.Delay(Timeout.InfiniteTimeSpan, token);
		}
		finally
		{
			lock (gate) state.ClearAll();
		}
	}
}
