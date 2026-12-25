using CortanaLib.Runtime;
using CortanaKernel.Infrastructure.Persistence;
using CortanaKernel.Application;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Primitives;
using CortanaLib.Contracts;

namespace CortanaKernel.Api.Endpoints;

public static class FabricEndpoints
{
	public static void MapFabric(this IEndpointRouteBuilder app)
	{
		RouteGroupBuilder sources = app.MapGroup("/sources").WithMetadata(new ModuleAccess(ModuleIds.Fabric)).WithTags("Fabric");

		sources.MapGet("", (Fabric fabric, HttpRequest request) =>
			{
				IReadOnlyList<SourceView> all = fabric.Views();
				string text = string.Join("\n", all.Select(view =>
					$"{view.Name} ({view.Kind}): {view.State}, {view.Outputs} outputs, {view.Inputs} inputs"));

				return ApiResults.Ok(request, text, new SourceListResponse(all));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Every hardware source and what it offers").Produces<SourceListResponse>();

		app.MapGet("/channels", (Fabric fabric, HttpRequest request) =>
			{
				IReadOnlyList<ChannelView> all = fabric.Channels();
				string text = string.Join("\n", all.Select(view =>
					$"{view.Source}/{view.Channel} ({(view.IsOutput ? "output" : "input")}): {(view.Registered ? view.RegisteredAs : "free")}"));

				return ApiResults.Ok(request, text, new ChannelListResponse(all));
			})
			.WithMetadata(new ModuleAccess(ModuleIds.Fabric))
			.Access(ApiAccess.ReadOnly).WithTags("Fabric").WithSummary("Every channel the hardware exposes, and whether something is registered on it")
			.Produces<ChannelListResponse>();

		RouteGroupBuilder registrations = app.MapGroup("/registrations").WithMetadata(new ModuleAccess(ModuleIds.Fabric)).WithTags("Fabric");

		registrations.MapGet("", (Fabric fabric, HttpRequest request) =>
			{
				if (fabric.RegistrationIssue is { } issue) return ApiResults.Unavailable(request, issue);

				var all = new Registrations(
					[.. fabric.Devices(_ => null).Select(view => fabric.Device(view.Device)!)],
					fabric.Declared,
					fabric.Composites);

				return ApiResults.Ok(request,
					$"{all.Devices.Count} devices, {all.Sensors.Count} sensors, {all.Composites.Count} composites", all);
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Every virtual device and sensor you have registered").Produces<Registrations>();

		registrations.MapPost("/devices", (VirtualDevice body, DeviceService devices, HttpRequest request) =>
				ApiResults.From(request, devices.Register(body), device => $"{device.Name} is on {string.Join(", ", device.Channels.Select(channel => $"{channel.Source}/{channel.Channel}"))}"))
			.Access(ApiAccess.Sensitive).WithSummary("Create a virtual device on a hardware channel");

		registrations.MapPost("/sensors", (VirtualSensor body, Fabric fabric, HttpRequest request) =>
				ApiResults.From(request, fabric.Register(body), sensor => $"{sensor.Name} reads {sensor.Source}/{sensor.Channel}"))
			.Access(ApiAccess.Sensitive).WithSummary("Create a virtual sensor on a hardware channel");

		registrations.MapPost("/composites", (Composite body, Fabric fabric, AutomationService automation, HttpRequest request) =>
			{
				Result<Composite> saved = fabric.Register(body);
				if (saved.IsOk) automation.Reevaluate();

				return ApiResults.From(request, saved,
					composite => $"{composite.Name} is {string.Join(composite.Mode == BindMode.All ? " and " : " or ", composite.Inputs.Select(input => input.Sensor))}");
			})
			.Access(ApiAccess.Sensitive).WithSummary("Create a sensor Cortana works out from other sensors, such as presence");

		registrations.MapDelete("/{id}", (string id, DeviceService devices, BindStore binds, WarningStore alerts,
				AutomationService automation, HttpRequest request) =>
			{
				Result<string> removed = devices.Unregister(id);
				if (!removed.IsOk) return ApiResults.From(request, removed);

				Result<IReadOnlyList<string>> bindCleanup = binds.Purge(id, id);
				Result<IReadOnlyList<string>> warningCleanup = alerts.Purge(id, id);
				automation.Reevaluate();
				if (!bindCleanup.IsOk || !warningCleanup.IsOk)
				{
					string failure = string.Join(". ", new[] { bindCleanup.Error, warningCleanup.Error }.Where(error => error.Length > 0));
					return ApiResults.Unavailable(request, $"{removed.Value}. {failure}");
				}

				string[] cascade = [.. bindCleanup.Value, .. warningCleanup.Value];
				return ApiResults.From(request, Result.Ok(cascade.Length == 0
					? removed.Value
					: $"{removed.Value}, and {string.Join("; ", cascade)}"));
			})
			.Access(ApiAccess.Sensitive).WithSummary("Remove a virtual device or sensor, and anything bound to it");

		app.MapGet("/layout", (JsonLayoutRepository layout, Fabric fabric, HttpRequest request) =>
			{
				Result<DashboardLayout?> stored = layout.Load();
				if (!stored.IsOk) return ApiResults.Unavailable(request, "Could not read the dashboard layout");

				DashboardLayout current = stored.Value ?? new DashboardLayout(
					[.. fabric.Registered.Where(sensor => sensor.Source == SourceIds.Station).Select(sensor => sensor.Id)],
					[.. fabric.RegisteredDevices.Select(device => device.Id)]);
				return ApiResults.Ok(request, $"{current.Sensors.Count} sensors, {current.Devices.Count} devices on the dashboard", current);
			})
			.Access(ApiAccess.ReadOnly).WithTags("Fabric").WithSummary("What the dashboard shows").Produces<DashboardLayout>();

		app.MapPost("/layout", (DashboardLayout body, JsonLayoutRepository layout, HttpRequest request) =>
				body is not { Devices: not null, Sensors: not null }
					? ApiResults.BadRequest(request, "Provide devices and sensors for the dashboard")
					: layout.Save(body)
						? ApiResults.Message(request, "Dashboard updated")
						: ApiResults.Unavailable(request, "Could not save the dashboard layout"))
			.Access(ApiAccess.Sensitive).WithTags("Fabric").WithSummary("Choose what the dashboard shows");

		app.MapGet("/layout/commands", (JsonLayoutRepository layout, HttpRequest request) =>
			{
				Result<CommandLayout?> stored = layout.LoadCommands();
				return stored.IsOk
					? ApiResults.Ok(request, "command layout", stored.Value ?? new CommandLayout())
					: ApiResults.Unavailable(request, "Could not read the command layout");
			})
			.Access(ApiAccess.ReadOnly).WithTags("Fabric").WithSummary("What machine commands the web app shows").Produces<CommandLayout>();

		app.MapPost("/layout/commands", (CommandLayout body, JsonLayoutRepository layout, HttpRequest request) =>
				body is { Dashboard: null, Hidden: null, RaspberryHidden: null }
					? ApiResults.BadRequest(request, "Provide a command selection")
					: layout.SaveCommands(body)
						? ApiResults.Message(request, "command layout updated")
						: ApiResults.Unavailable(request, "Could not save the command layout"))
			.Access(ApiAccess.Sensitive).WithTags("Fabric").WithSummary("Choose which machine commands the web app shows");

		RouteGroupBuilder warnings = app.MapGroup("/warnings").WithMetadata(new ModuleAccess(ModuleIds.Warnings)).WithTags("Fabric");

		warnings.MapGet("", (WarningStore store, WarningState state, HttpRequest request) =>
			{
				IReadOnlyList<WarningView> all =
					[.. store.All().Select(warning => new WarningView(warning, state.IsActive(warning.Id), state.Since(warning.Id)))];

				string text = all.Count == 0
					? "Nothing is watched"
					: string.Join("\n", all.Select(view =>
						$"[{view.Warning.Id}] {view.Warning.Name}: {(view.Active ? "active" : "quiet")} " +
						$"({string.Join(", ", view.Warning.Triggers.Select(trigger => TriggerText.Describe(trigger)))})"));

				return ApiResults.Ok(request, text, new WarningListResponse(all, store.Adrift(FabricDefaults.Warnings)));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("What Cortana watches for, and whether it is firing").Produces<WarningListResponse>();

		warnings.MapPost("", (Warning body, WarningStore store, HttpRequest request) =>
				ApiResults.From(request, store.Save(body), warning => $"Watching {warning.Triggers.Count} sensor(s) for {warning.Name}"))
			.Access(ApiAccess.Sensitive).WithSummary("Create or replace a warning");

		warnings.MapPost("/{id}/level", (string id, WarningLevelRequest body, WarningStore store, HttpRequest request) =>
				body.Level is { } level
					? ApiResults.From(request, store.SetLevel(id, level), warning => $"{warning.Name}: {warning.Level}")
					: ApiResults.BadRequest(request, "Choose Info, Warning, or Alert"))
			.Access(ApiAccess.Sensitive).WithSummary("Set the notification level for one warning");

		warnings.MapPost("/{id}/restore", (string id, WarningStore store, HttpRequest request) =>
				ApiResults.From(request, store.Restore(id, FabricDefaults.Warnings),
					warning => $"{warning.Id} is back to what ships with Cortana"))
			.Access(ApiAccess.Sensitive).WithSummary("Puts one shipped warning back to its default triggers");

		warnings.MapDelete("/{id}", (string id, WarningStore store, HttpRequest request) =>
				ApiResults.From(request, store.Delete(id)))
			.Access(ApiAccess.Sensitive).WithSummary("Remove a warning");

		RouteGroupBuilder binds = app.MapGroup("/binds").WithMetadata(new ModuleAccess(ModuleIds.Automation)).WithTags("Fabric");

		binds.MapGet("", (BindStore store, AutomationService automation, HttpRequest request) =>
			{
				IReadOnlyList<Bind> all = store.All();
				IReadOnlyList<BindStatusView> status = automation.Engine.BindStatus;

				string text = all.Count == 0
					? "Nothing is bound"
					: string.Join("\n", all.Select(bind =>
					{
						string target = BindRules.IsCommandBind(bind)
							? string.Join(" / ", new[]
							{
								bind.OnAction is { } on ? $"On: {BindRules.DescribeAction(on)}" : null,
								bind.OffAction is { } off ? $"Off: {BindRules.DescribeAction(off)}" : null
							}.Where(part => part is not null))
							: bind.Device;
						return $"[{(bind.Name.Length > 0 ? bind.Name : bind.Id)}] {target} <- " +
							$"{string.Join($" {bind.Mode} ", bind.Triggers.Select(trigger => trigger.Sensor))}" +
							$"{(status.FirstOrDefault(entry => entry.Bind == bind.Id) is { } current ? $", {current.Outcome}: {current.Reason}" : "")}";
					}));

				return ApiResults.Ok(request, text, new BindListResponse(all, status, store.Adrift(FabricDefaults.Binds)));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Which sensors drive which devices or commands").Produces<BindListResponse>();

		binds.MapPost("", (Bind body, BindStore store, AutomationService automation, HttpRequest request) =>
			{
				Result<Bind> saved = store.Save(body);
				if (saved.IsOk) automation.Reevaluate();

				return ApiResults.From(request, saved, bind => BindRules.IsCommandBind(bind)
					? $"Bound {(bind.Name.Length > 0 ? bind.Name : bind.Id)} to {bind.Triggers.Count} trigger(s)"
					: $"Bound {bind.Device} to {bind.Triggers.Count} trigger(s)" +
						(bind.Triggers.Any(trigger => trigger.Sustains)
							? ""
							: ", though nothing keeps it on so the bind will never switch it off"));
			})
			.Access(ApiAccess.Sensitive).WithSummary("Create or replace a binding");

		binds.MapPost("/{id}/restore", (string id, BindStore store, AutomationService automation, HttpRequest request) =>
			{
				Result<Bind> restored = store.Restore(id, FabricDefaults.Binds);
				if (restored.IsOk) automation.Reevaluate();

				return ApiResults.From(request, restored, bind => $"{bind.Id} is back to what ships with Cortana");
			})
			.Access(ApiAccess.Sensitive).WithSummary("Puts one shipped bind back to its default triggers");

		binds.MapDelete("/{id}", (string id, BindStore store, AutomationService automation, HttpRequest request) =>
			{
				Result<string> removed = store.Delete(id);
				if (removed.IsOk) automation.Reevaluate();

				return ApiResults.From(request, removed);
			})
			.Access(ApiAccess.Sensitive).WithSummary("Remove a binding");
	}
}
