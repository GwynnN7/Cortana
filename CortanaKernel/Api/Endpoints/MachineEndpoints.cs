using CortanaKernel.Domain.Services;
using CortanaKernel.Application;
using CortanaKernel.Infrastructure.Network;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Api.Endpoints;

/// The desktop computer, the Raspberry and their metrics.
public static class MachineEndpoints
{
	public static void MapMachineEndpoints(this IEndpointRouteBuilder app)
	{
		app.MapPost("/utility/wake-on-lan", (WakeOnLanRequest body, IHostMachine host, HttpRequest request) =>
				ApiResults.From(request, host.WakeComputer(body.MacAddress, body.NetworkInterface)))
			.Access(ApiAccess.Sensitive).WithTags("Utility").WithSummary("Sends a Wake-on-LAN packet from the Pi");

		RouteGroupBuilder computer = app.MapGroup("/computer").WithMetadata(new ModuleAccess(ModuleIds.Fabric)).WithTags("Computer");

		computer.MapGet("", (DeviceService devices, HttpRequest request) =>
			{
				bool connected = devices.ComputerConnected;

				return ApiResults.Ok(request, connected ? "Desktop agent connected" : "Desktop agent offline",
					new DeviceView(DeviceIds.Computer, "Computer", connected ? "🖥" : "💤",
						SourceIds.Computer, connected ? PowerState.On : PowerState.Off, null, Uncertain: !connected));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Whether the desktop agent is connected").Produces<DeviceView>();

		computer.MapPost("", async (ComputerRequest body, DeviceService devices, HttpRequest request, CancellationToken token) =>
				ApiResults.From(request, await devices.CommandComputer(body.Command, body.Argument, RequestOrigin.From(request), token)))
			.Access(ApiAccess.Sensitive).WithSummary("Sends a command to the desktop agent");

		RouteGroupBuilder raspberry = app.MapGroup("/raspberry").WithMetadata(new ModuleAccess(ModuleIds.Fabric)).WithTags("Raspberry");

		raspberry.MapGet("", async (DeviceService devices, HttpRequest request, CancellationToken token) =>
			{
				IReadOnlyList<RaspberryInfoView> info = await devices.HostInformation(token);
				return ApiResults.Ok(request, string.Join("\n", info.Select(view => $"{view.Info}: {view.Value}{view.Unit}")), info);
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Temperature, location, gateway and public IP")
			.Produces<IReadOnlyList<RaspberryInfoView>>();

		raspberry.MapGet("/{info}", async (string info, DeviceService devices, HttpRequest request, CancellationToken token) =>
			{
				if (!ApiResults.TryParse(info, out RaspberryInfo parsed)) return ApiResults.Unknown<RaspberryInfo>(request, "Property", info);

				return ApiResults.From(request, await devices.HostInformation(parsed, token),
					value => (value + Units.For(parsed), new RaspberryInfoView(parsed, value, Units.For(parsed))));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("One Raspberry Pi property").Produces<RaspberryInfoView>();

		raspberry.MapPost("", async (RaspberryRequest body, DeviceService devices, HttpRequest request, CancellationToken token) =>
				ApiResults.From(request, await devices.CommandRaspberry(body.Command, body.Argument, RequestOrigin.From(request), token)))
			.Access(ApiAccess.Sensitive).WithSummary("Shuts down, reboots, adjusts display brightness, or runs a shell command on the Pi");

		RouteGroupBuilder metrics = app.MapGroup("/metrics").WithMetadata(new ModuleAccess(ModuleIds.Fabric)).WithTags("Metrics");

		metrics.MapGet("/computer", (SensorService sensors, DesktopComputerEndpoint desktop, HttpRequest request) =>
			{
				if (sensors.Source(SourceIds.Computer) is not { } source)
					return ApiResults.NotFound(request, "The computer has not reported anything yet");

				SourceView view = source with { Desktop = desktop.View };
				return ApiResults.Ok(request, Describe(view, sensors), view);
			})
			.Access(ApiAccess.ReadOnly).WithSummary("What the desktop says about itself").Produces<SourceView>();

		metrics.MapGet("/raspberry", (SensorService sensors, HttpRequest request) =>
				sensors.Source(SourceIds.Raspberry) is { } view
					? ApiResults.Ok(request, Describe(view, sensors), view)
					: ApiResults.NotFound(request, "The Pi has not reported anything yet"))
			.Access(ApiAccess.ReadOnly).WithSummary("What the Pi says about itself").Produces<SourceView>();
	}

	/// A source in plain text: what it says about itself, then what it is reading
	private static string Describe(SourceView view, SensorService sensors)
	{
		var lines = new List<string> { $"{view.Id} ({view.State.ToString().ToLowerInvariant()})" };

		if (view.Desktop is { } desktop)
		{
			lines.Add($"Connected since: {desktop.ConnectedSince?.ToString("O") ?? "disconnected"}");
			lines.Add($"Last metrics: {desktop.LastReadingAt?.ToString("O") ?? "never"}");
			lines.Add($"Last facts: {desktop.LastFactsAt?.ToString("O") ?? "never"}");
			if (desktop.LastCommand is { } command)
				lines.Add($"Last command: {command.Command} ({command.Status}) at {command.At:O}: {command.Detail}");
			if (!desktop.Connected || desktop.LastReadingAt < desktop.ConnectedSince)
				lines.AddRange(desktop.LastReadings.Select(reading => $"{reading.Key} (last reported): {reading.Value}"));
		}

		lines.AddRange(view.Facts.Select(fact => $"{fact.Key}: {fact.Value}"));
		lines.AddRange(sensors.All()
			.Where(sensor => sensor.Source == view.Id && sensor.Available)
			.Select(sensor => $"{sensor.Name}: {sensor.Value}{sensor.Unit}"));

		return string.Join("\n", lines);
	}
}
