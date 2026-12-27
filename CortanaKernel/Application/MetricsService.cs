using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Services;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

/// Samples the Raspberry locally and turns any machine sample into readings plus facts
public sealed class MetricsService(Fabric fabric, IHostMachine? host = null, IBacklightMemory? display = null)
{
	private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

	/// The live numbers are sensors; the slow ones describe the machine
	public static Dictionary<string, double> Readings(MachineSample sample, int? displayBrightness = null)
	{
		var readings = new Dictionary<string, double>
		{
			["cpu"] = Math.Round(sample.CpuLoad, 1),
			["cpu_temp"] = Math.Round(sample.CpuTemp, 1),
			["ram"] = sample.MemoryTotal > 0 ? Math.Round(sample.MemoryUsed / sample.MemoryTotal * 100, 1) : 0,
			["disk"] = sample.DiskTotal > 0 ? Math.Round(sample.DiskUsed / sample.DiskTotal * 100, 1) : 0
		};
		if (displayBrightness is { } brightness) readings["brightness"] = brightness;
		return readings;
	}

	public static Dictionary<string, string> Facts(MachineSample sample, (string Down, string Up)? net = null)
	{
		var facts = new Dictionary<string, string>(
		[
			new("name", sample.Host),
			new("os", sample.Os),
			new("memory", $"{sample.MemoryUsed:F1}/{sample.MemoryTotal:F1} GB"),
			.. MachineMetrics.DiskFacts(sample),
			new("uptime", Units.Elapsed(TimeSpan.FromSeconds(sample.Uptime)))
		]);
		if (net is { } n)
		{
			facts["net_down"] = n.Down;
			facts["net_up"] = n.Up;
		}
		return facts;
	}

	private void Publish(MachineSample sample)
	{
		int? brightness = host?.DisplayBrightness;
		display?.Remember(brightness);
		fabric.Describe(SourceIds.Raspberry, Facts(sample, MachineMetrics.NetworkRates()));
		fabric.Observe(SourceIds.Raspberry, Readings(sample, brightness), DateTimeOffset.Now);
	}

	internal async Task Run(CancellationToken stoppingToken)
	{
		Publish(MachineMetrics.Collect());

		using var timer = new PeriodicTimer(Interval);
		while (await timer.WaitForNextTickAsync(stoppingToken))
			Publish(MachineMetrics.Collect());
	}
}
