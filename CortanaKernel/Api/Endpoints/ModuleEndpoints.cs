using CortanaKernel.Application;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Api.Endpoints;

public static class ModuleEndpoints
{
	public static void MapModules(this IEndpointRouteBuilder app)
	{
		RouteGroupBuilder group = app.MapGroup("/modules").WithTags("Modules");

		group.MapGet("", (KernelModules modules) => ApiResults.Json(modules.All()))
			.Access(ApiAccess.ReadOnly).WithSummary("Configured and effective state of every Kernel module")
			.Produces<IReadOnlyList<ModuleStatus>>();

		group.MapPost("/{module}", Switch)
			.Access(ApiAccess.Sensitive).WithSummary("Enables or disables a module in the running Kernel");

		RouteGroupBuilder plugins = app.MapGroup("/plugins").WithTags("Modules");
		plugins.MapGet("", (KernelModules modules) => ApiResults.Json(new PluginListResponse(modules.Views())))
			.Access(ApiAccess.ReadOnly).Produces<PluginListResponse>();
		plugins.MapPost("/{module}", Switch).Access(ApiAccess.Sensitive);
		plugins.MapPost("/bot-heartbeat", (BotHeartbeat body, IntegrationHealth health, HttpRequest request) =>
				health.Report(RequestOrigin.From(request).Surface, body)
					? ApiResults.Message(request, "Heartbeat recorded")
					: ApiResults.BadRequest(request, "Only a bot surface can report connection health"))
			.Access(ApiAccess.ReadOnly).WithSummary("Records bot connection telemetry");
	}

	private static async Task<IResult> Switch(string module, SwitchRequest? body, KernelModules modules, HttpRequest request, CancellationToken token) =>
		ApiResults.From(request, await modules.Switch(module, body?.Action ?? SwitchAction.Toggle, token));
}
