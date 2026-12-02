using System.Text.Json;
using CortanaKernel.Application;
using CortanaKernel.Infrastructure.Push;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Api.Endpoints;

public static class HomeEndpoints
{
	private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(20);
	private static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(120);

	public static void MapHomeEndpoints(this IEndpointRouteBuilder app)
	{
		app.MapGet("/", (HttpRequest request) => ApiResults.Message(request, "Hi, I'm Cortana"))
			.Access(ApiAccess.Public).WithTags("Home").WithSummary("Identifies the service. Reachable without an API key");

		app.MapGet("/health", (HttpRequest request) => ApiResults.Message(request, "OK"))
			.Access(ApiAccess.Public).WithTags("Home").WithSummary("Liveness probe. Reachable without an API key");

		app.MapGet("/snapshot", async (SnapshotService snapshots, HttpRequest request, CancellationToken token) =>
				ApiResults.Ok(request, "Cortana is Online", await snapshots.Build(token)))
			.Access(ApiAccess.ReadOnly).WithTags("Home").WithSummary("The whole system state in one read")
			.Produces<CortanaSnapshot>();

		app.MapPost("/mood/acknowledge", async (AcknowledgeConcernRequest body, SnapshotService snapshots, HttpRequest request, CancellationToken token) =>
			{
				if (!Guid.TryParseExact(body.Id, "N", out _)) return ApiResults.BadRequest(request, "Choose a concern to acknowledge");
				await snapshots.Acknowledge(body.Id, token);
				return ApiResults.Message(request, "Concern reviewed");
			})
			.Access(ApiAccess.Sensitive).WithSummary("Acknowledges a mood concern while its underlying condition is active");

		app.MapGet("/events", StreamState)
			.Access(ApiAccess.ReadOnly).WithTags("Home").WithSummary("Server-sent stream of snapshots, pushed whenever anything changes");

		app.MapGet("/events/notifications", StreamNotifications)
			.Access(ApiAccess.ReadOnly).WithTags("Home").WithSummary("Server-sent stream of notifications for one delivery channel");
	}

	/// The client fetches a snapshot, then receives a newer one on every change
	private static async Task StreamState(HttpContext context, SnapshotService snapshots, StateBroadcaster broadcaster, CancellationToken token)
	{
		Prepare(context);

		using StateBroadcaster.StateSubscription subscription = broadcaster.SubscribeState();
		await Send(context, "status", await snapshots.Build(token), token);

		while (!token.IsCancellationRequested)
		{
			try
			{
				using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(token);
				heartbeat.CancelAfter(Heartbeat);
				await subscription.Reader.ReadAsync(heartbeat.Token);
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
			catch (OperationCanceledException)
			{
				return;
			}

			await Task.Delay(Coalesce, token);
			await Send(context, "status", await snapshots.Build(token), token);
		}
	}

	private static async Task StreamNotifications(HttpContext context, StateBroadcaster broadcaster, PushService statusService, string? channel, bool? status, CancellationToken token)
	{
		if (!Enum.TryParse(channel, true, out NotificationChannel target)) target = NotificationChannel.Web;

		if (target == NotificationChannel.Android && status == true)
		{
			await StreamAndroid(context, broadcaster, statusService.AndroidStatus, token);
			return;
		}

		Prepare(context);

		using StateBroadcaster.NotificationSubscription subscription = broadcaster.SubscribeNotifications(target);
		await context.Response.StartAsync(token);

		while (!token.IsCancellationRequested)
		{
			NotificationEnvelope envelope;
			try
			{
				using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(token);
				heartbeat.CancelAfter(Heartbeat);
				envelope = await subscription.Reader.ReadAsync(heartbeat.Token);
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested)
			{
				await context.Response.WriteAsync(": heartbeat\n\n", token);
				await context.Response.Body.FlushAsync(token);
				continue;
			}
			catch (OperationCanceledException)
			{
				return;
			}

			await Send(context, "notification", envelope, token);
		}
	}

	internal static async Task StreamAndroid(HttpContext context, StateBroadcaster broadcaster,
		Func<CancellationToken, Task<AndroidStatus>> readStatus, CancellationToken token)
	{
		Prepare(context);
		using var changes = broadcaster.SubscribeState();
		using var alerts = broadcaster.SubscribeNotifications(NotificationChannel.Android, changes.Signal);
		AndroidStatus? displayed = null;
		long lastSent = System.Diagnostics.Stopwatch.GetTimestamp();

		while (!token.IsCancellationRequested)
		{
			// Snapshot pending alerts before computing status, so the status sent ahead of them sees their effects.
			var pending = new List<NotificationEnvelope>();
			while (pending.Count < 64 && alerts.Reader.TryRead(out NotificationEnvelope? alert)) pending.Add(alert);

			AndroidStatus current = await readStatus(token);
			if (displayed is null || displayed.StatusLine != current.StatusLine || displayed.Concern != current.Concern
				|| displayed.Enabled != current.Enabled || pending.Count > 0)
			{
				await Send(context, "status", current, token);
				displayed = current;
				lastSent = System.Diagnostics.Stopwatch.GetTimestamp();
			}
			else if (System.Diagnostics.Stopwatch.GetElapsedTime(lastSent) >= Heartbeat)
			{
				await context.Response.WriteAsync(": heartbeat\n\n", token);
				await context.Response.Body.FlushAsync(token);
				lastSent = System.Diagnostics.Stopwatch.GetTimestamp();
			}
			if (!current.Enabled) return;

			foreach (NotificationEnvelope alert in pending)
				await Send(context, "notification", alert, token);

			if (alerts.Reader.TryPeek(out _)) continue;
			TimeSpan untilHeartbeat = Heartbeat - System.Diagnostics.Stopwatch.GetElapsedTime(lastSent);
			using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
			wait.CancelAfter(untilHeartbeat > TimeSpan.Zero ? untilHeartbeat : TimeSpan.Zero);
			try
			{
				await changes.Reader.ReadAsync(wait.Token);
				await Task.Delay(Coalesce, token);
				changes.Reader.TryRead(out _);
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
		}
	}

	private static void Prepare(HttpContext context)
	{
		context.Response.Headers.ContentType = "text/event-stream";
		context.Response.Headers.CacheControl = "no-cache";
		context.Response.Headers["X-Accel-Buffering"] = "no";
	}

	private static async Task Send<T>(HttpContext context, string name, T payload, CancellationToken token)
	{
		string json = JsonSerializer.Serialize(payload, CortanaEnvironment.WireJson);
		await context.Response.WriteAsync($"event: {name}\ndata: {json}\n\n", token);
		await context.Response.Body.FlushAsync(token);
	}
}
