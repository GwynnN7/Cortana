using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Domain.Fabric;

public static class FabricDefaults
{
	public static readonly IReadOnlyList<SourceDescriptor> Sources =
	[
		new(SourceIds.Raspberry, SourceKind.Host, [], ["cpu", "cpu_temp", "ram", "disk", "brightness"]),
		new(SourceIds.Station, SourceKind.Station, [],
			[SensorIds.Motion, SensorIds.Light, SensorIds.Temperature, SensorIds.Humidity, SensorIds.Co2, SensorIds.Tvoc, "air_temperature"]),
		new(SourceIds.Kernel, SourceKind.Host, [], [SensorIds.Night, SensorIds.Sleep]),
		new(SourceIds.Computer, SourceKind.Computer, [],
			["cpu", "cpu_temp", "cpu_power", "gpu", "gpu_temp", "gpu_power", "ram", "vram", "disk", "at_desk", "locked", "gaming", "fullscreen"])
	];

	public static readonly Registrations Registered = new(
	[],
	[
		new VirtualSensor(SensorIds.Motion, "Motion", SourceIds.Station, SensorIds.Motion, "", ReadingKind.Boolean, "icon:motion", "",
			InStatus: true),
		new VirtualSensor(SensorIds.Light, "Light", SourceIds.Station, SensorIds.Light, " lux", ReadingKind.Number, "icon:sun", "", Min: 0, Max: 1000),
		new VirtualSensor(SensorIds.Temperature, "Temperature", SourceIds.Station, SensorIds.Temperature, "°C", ReadingKind.Number, "icon:thermo", "",
			Min: 10, Max: 40, InStatus: true),
		new VirtualSensor(SensorIds.Humidity, "Humidity", SourceIds.Station, SensorIds.Humidity, " %", ReadingKind.Number, "icon:drop", "", Min: 0, Max: 100),
		new VirtualSensor(SensorIds.Co2, "CO₂", SourceIds.Station, SensorIds.Co2, " ppm", ReadingKind.Number, "icon:co2", "", Min: 400, Max: 2000),
		new VirtualSensor(SensorIds.Tvoc, "TVOC", SourceIds.Station, SensorIds.Tvoc, " ppb", ReadingKind.Number, "icon:tvoc", "", Min: 0, Max: 1000),
		new VirtualSensor(SensorIds.Night, "Night", SourceIds.Kernel, SensorIds.Night, "", ReadingKind.Boolean, "icon:moon", "icon:sun"),
		new VirtualSensor(SensorIds.Sleep, "Sleep", SourceIds.Kernel, SensorIds.Sleep, "", ReadingKind.Boolean, "icon:bed", "icon:eye"),
		new VirtualSensor(SensorIds.DesktopConnected, "Desktop agent connected", SourceIds.Computer, SensorIds.DesktopConnected,
			"", ReadingKind.Boolean, "icon:computer", "", ReportsAvailability: true),
		new VirtualSensor("pc_cpu", "CPU", SourceIds.Computer, "cpu", " %", ReadingKind.Number, "icon:cpu", "", Min: 0, Max: 100),
		new VirtualSensor("pc_cpu_temp", "CPU Temp", SourceIds.Computer, "cpu_temp", "°C", ReadingKind.Number, "icon:cpu-temp", "", Min: 30, Max: 100),
		new VirtualSensor("pc_cpu_power", "CPU Power", SourceIds.Computer, "cpu_power", " W", ReadingKind.Number, "icon:power", "", Min: 0, Max: 150),
		new VirtualSensor("pc_gpu", "GPU", SourceIds.Computer, "gpu", " %", ReadingKind.Number, "icon:gpu", "", Min: 0, Max: 100),
		new VirtualSensor("pc_gpu_temp", "GPU Temp", SourceIds.Computer, "gpu_temp", "°C", ReadingKind.Number, "icon:gpu-temp", "", Min: 30, Max: 100),
		new VirtualSensor("pc_gpu_power", "GPU Power", SourceIds.Computer, "gpu_power", " W", ReadingKind.Number, "icon:power", "", Min: 0, Max: 180),
		new VirtualSensor("pc_ram", "RAM", SourceIds.Computer, "ram", " %", ReadingKind.Number, "icon:ram", "", Min: 0, Max: 100),
		new VirtualSensor("pc_vram", "VRAM", SourceIds.Computer, "vram", " %", ReadingKind.Number, "icon:vram", "", Min: 0, Max: 100),
		new VirtualSensor("pi_cpu", "CPU", SourceIds.Raspberry, "cpu", " %", ReadingKind.Number, "icon:cpu", "", Min: 0, Max: 100),
		new VirtualSensor("pi_cpu_temp", "CPU Temp", SourceIds.Raspberry, "cpu_temp", "°C", ReadingKind.Number, "icon:cpu-temp", "", Min: 25, Max: 100),
		new VirtualSensor("pi_ram", "RAM", SourceIds.Raspberry, "ram", " %", ReadingKind.Number, "icon:ram", "", Min: 0, Max: 100),
		new VirtualSensor("pi_disk", "Disk", SourceIds.Raspberry, "disk", " %", ReadingKind.Number, "icon:disk", "", Min: 0, Max: 100),
		new VirtualSensor(SensorIds.PiBrightness, "Display", SourceIds.Raspberry, "brightness", " %", ReadingKind.Number, "icon:sun", "", Min: 0, Max: 100),
		new VirtualSensor("at_desk", "Active", SourceIds.Computer, "at_desk", "", ReadingKind.Boolean, "icon:activity", "icon:away", ReportsAvailability: true),
		new VirtualSensor("locked", "LockScreen", SourceIds.Computer, "locked", "", ReadingKind.Boolean, "icon:lock", "icon:unlock", ReportsAvailability: true),
		new VirtualSensor("gaming", "Gaming", SourceIds.Computer, "gaming", "", ReadingKind.Boolean, "icon:gaming", "", ReportsAvailability: true),
		new VirtualSensor("fullscreen", "Fullscreen", SourceIds.Computer, "fullscreen", "", ReadingKind.Boolean, "icon:fullscreen", "icon:window", ReportsAvailability: true)
	],
	[
		// Presence is not a built-in any more, it is the composite that happens to ship. Motion may
		// announce somebody; the desk may only keep them, because a machine can be switched on from
		// anywhere. Delete it, rename it, or add one per room - nothing downstream knows the difference
		new Composite(SensorIds.Presence, "Presence",
		[
			new CompositeInput(SensorIds.Motion),
			new CompositeInput("at_desk", Starts: false)
		], IconHigh: "icon:presence", IconLow: "icon:away", InStatus: false)
	]);

	public static readonly IReadOnlyList<Warning> Warnings =
	[
		new("air-quality", "Air quality", "Air quality low, open the window",
		[
			new Trigger(SensorIds.Presence, TriggerKind.IsTrue),
			new Trigger(SensorIds.Co2, TriggerKind.Above, High: 1000, Sustains: false),
			new Trigger(SensorIds.Tvoc, TriggerKind.Above, High: 600, Sustains: false)
		], Icon: "icon:air-alert")
	];

	public static readonly IReadOnlyList<Bind> Binds = [];
}
