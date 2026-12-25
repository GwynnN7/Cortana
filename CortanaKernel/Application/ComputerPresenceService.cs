using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Common;
using CortanaLib.Contracts;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public interface IComputerPresence
{
	void Changed(bool connected);
	void LinkChanged();
	void ActivityChanged(DesktopActivity activity);
	void Observed(IReadOnlyDictionary<string, double> values);
	void Described(IReadOnlyDictionary<string, string> facts);
}

public sealed class ComputerPresenceService(
	ActivityRegistry activity,
	Fabric fabric,
	Lazy<SensorService> sensors,
	IEventBus bus) : IComputerPresence
{
	private int _connected;

	public void Observed(IReadOnlyDictionary<string, double> values)
	{
		// Older agents send 0 for an unknown reading immediately after the activity frame.
		if (activity.Current is { IdleSeconds: < 0 } && values.ContainsKey("at_desk"))
			values = values.Where(entry => entry.Key != "at_desk").ToDictionary();
		if (values.Count > 0) sensors.Value.Observe(SourceIds.Computer, values, DateTimeOffset.Now);
	}

	public void Described(IReadOnlyDictionary<string, string> facts) => fabric.Describe(SourceIds.Computer, facts);

	public void ActivityChanged(DesktopActivity update)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (activity.Set(update)) bus.Publish(new DesktopActivityChanged(update, now));
		sensors.Value.Observe(SourceIds.Computer, new Dictionary<string, double> { ["fullscreen"] = update.Fullscreen ? 1 : 0 }, now);
		if (update.IdleSeconds < 0 && fabric.ClearReading(SourceIds.Computer, "at_desk"))
			bus.Publish(new SensorReadingReceived(now));
	}

	public void LinkChanged() => bus.Publish(new DesktopLinkChanged(DateTimeOffset.Now));

	public void Changed(bool connected)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (connected) fabric.Touch(SourceIds.Computer);
		else
		{
			fabric.Dropped(SourceIds.Computer);
			activity.Clear();
			bus.Publish(new SensorAvailabilityChanged(false, now));
		}

		LinkChanged();
		Log.Write("Computer", connected ? "Desktop agent connected" : "Desktop agent disconnected");
		bool wasConnected = Interlocked.Exchange(ref _connected, connected ? 1 : 0) != 0;
		if (wasConnected != connected) bus.Publish(new ComputerConnectionChanged(connected, now));
	}
}
