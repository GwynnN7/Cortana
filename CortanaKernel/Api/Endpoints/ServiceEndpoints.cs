using CortanaKernel.Application;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Api.Endpoints;

public static class ServiceEndpoints
{
	public static void MapServiceEndpoints(this IEndpointRouteBuilder app)
	{
		RouteGroupBuilder group = app.MapGroup("/services").WithTags("Services");

		group.MapGet("", async (ServiceControlService services, HttpRequest request, CancellationToken token) =>
			{
				IReadOnlyList<ServiceView> all = await services.All(token);
				string text = string.Join("\n", all.Select(view => $"{view.Service} is {(view.Running ? "running" : "not running")}"));
				return ApiResults.Ok(request, text, all);
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Running state of every Cortana service").Produces<IReadOnlyList<ServiceView>>();

		group.MapGet("/journal", async (int? lines, ServiceControlService services, HttpRequest request, CancellationToken token) =>
			{
				Result<IReadOnlyList<JournalEntry>> result = await services.AllStructuredJournals(lines ?? 40, token);
				if (!result.IsOk) return ApiResults.Unavailable(request, result.Error);

				string text = result.Value.Count == 0
					? "No journal entries"
					: string.Join("\n", result.Value.Select(entry => $"{entry.Timestamp?.ToLocalTime():HH:mm:ss} [{entry.Service}/{entry.Severity}] {entry.Message}"));
				return ApiResults.Ok(request, text, new JournalListResponse(result.Value));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Merged structured systemd journal entries across all services").Produces<JournalListResponse>();

		group.MapGet("/{service}", async (string service, ServiceControlService services, HttpRequest request, CancellationToken token) =>
			{
				if (!ApiResults.TryParse(service, out ServiceId parsed)) return ApiResults.Unknown<ServiceId>(request, "Service", service);

				bool running = await services.IsRunning(parsed, token);
				return ApiResults.Ok(request, running ? $"{parsed} is running" : $"{parsed} is not running", new ServiceView(parsed, running));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Running state of one service").Produces<ServiceView>();

		group.MapPost("/{service}", async (string service, ServiceRequest body, ServiceControlService services, HttpRequest request, CancellationToken token) =>
			{
				if (!ApiResults.TryParse(service, out ServiceId parsed)) return ApiResults.Unknown<ServiceId>(request, "Service", service);

				return ApiResults.From(request, await services.Control(parsed, body.Action, token));
			})
			.Access(ApiAccess.Sensitive).WithSummary("Starts, stops or restarts a service");

		group.MapGet("/{service}/journal", async (string service, int? lines, ServiceControlService services, HttpRequest request, CancellationToken token) =>
			{
				if (!ApiResults.TryParse(service, out ServiceId parsed)) return ApiResults.Unknown<ServiceId>(request, "Service", service);

				if (WantsJson(request))
				{
					Result<IReadOnlyList<JournalEntry>> structured = await services.StructuredJournal(parsed, lines ?? 100, token);
					return structured.IsOk
						? ApiResults.Json(new JournalListResponse(structured.Value))
						: ApiResults.Unavailable(request, structured.Error);
				}

				return ApiResults.From(request, await services.Journal(parsed, lines ?? 100, token));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Recent systemd journal lines for one service").Produces<JournalListResponse>();
	}

	private static bool WantsJson(HttpRequest request)
	{
		string accept = request.Headers.Accept.ToString();
		return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
	}
}
