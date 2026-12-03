using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Common;
using CortanaLib.Contracts;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Primitives;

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
	Fabric devices,
	ActivityRegistry activity,
	Fabric fabric,
	Lazy<SensorService> sensors,
	NotificationService notifications,
	IEventBus bus) : IComputerPresence
{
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
		if (update.IdleSeconds < 0 && fabric.ClearReading(SourceIds.Computer, "at_desk"))
			bus.Publish(new SensorReadingReceived(now));
	}

	public void LinkChanged() => bus.Publish(new DesktopLinkChanged(DateTimeOffset.Now));

	public void Changed(bool connected)
	{
		if (connected) fabric.Touch(SourceIds.Computer);
		else
		{
			fabric.Dropped(SourceIds.Computer);
			activity.Clear();
		}

		PowerState state = connected ? PowerState.On : PowerState.Off;
		bool moved = devices.Machine is { } machine && devices.Set(machine.Id, state);
		if (moved && devices.Machine is { } changed)
			bus.Publish(new DeviceStateChanged(changed.Id, state, CommandOrigin.Internal, DateTimeOffset.Now));

		LinkChanged();
		if (!moved) return;

		notifications.Raise(NotificationSource.Computer, connected ? "Computer Online" : "Computer Offline",
			reason: connected ? "the desktop agent connected" : "the desktop agent disconnected", type: "desktop-connection");
		bus.Publish(new ComputerConnectionChanged(connected, DateTimeOffset.Now));
	}
}
