using System.Text.Json;
using CortanaKernel.Application;
using CortanaKernel.Infrastructure.Push;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Api.Endpoints;

public sealed record KernelStatus(string Status, IReadOnlyList<ModuleStatus> Modules);

public static class HomeEndpoints
{
	private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(20);
	private static readonly TimeSpan MaxAndroidHeartbeat = TimeSpan.FromSeconds(105);
	private static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(120);

	public static void MapHomeEndpoints(this IEndpointRouteBuilder app)
	{
		app.MapGet("/", (HttpRequest request) => ApiResults.Message(request, "Hi, I'm Cortana"))
			.Access(ApiAccess.Public).WithTags("Home").WithSummary("Identifies the service. Reachable without an API key");

		app.MapGet("/health", (HttpRequest request) => ApiResults.Message(request, "OK"))
			.Access(ApiAccess.Public).WithTags("Home").WithSummary("Liveness probe. Reachable without an API key");

		app.MapGet("/status", (KernelModules modules, HttpRequest request) =>
				ApiResults.Ok(request, "Cortana Kernel is online", new KernelStatus("online", modules.All())))
			.Access(ApiAccess.ReadOnly).WithTags("Home").WithSummary("Core status and live module availability").Produces<KernelStatus>();

		app.MapGet("/snapshot", async (SnapshotService snapshots, HttpRequest request, CancellationToken token) =>
				ApiResults.Ok(request, "Cortana is Online", await snapshots.Build(token)))
			.Access(ApiAccess.ReadOnly).WithTags("Home").WithSummary("The whole system state in one read")
			.Produces<CortanaSnapshot>();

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

	private static async Task StreamNotifications(HttpContext context, StateBroadcaster broadcaster, Lazy<PushService> statusService,
		KernelModules modules, string? channel, bool? status, int? heartbeat, CancellationToken token)
	{
		if (!Enum.TryParse(channel, true, out NotificationChannel target)) target = NotificationChannel.Web;

		if (target == NotificationChannel.Android && status == true)
		{
			await StreamAndroid(context, broadcaster, statusService.Value.ReadAndroidStatus, token, AndroidHeartbeat(heartbeat));
			return;
		}

		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.Notifications);
		if (lease is null)
		{
			await ApiResults.Unavailable(context.Request, "Notifications are off").ExecuteAsync(context);
			return;
		}
		using var stream = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
		token = stream.Token;
		Prepare(context);

		using StateBroadcaster.NotificationSubscription subscription = broadcaster.SubscribeNotifications(target);
		await context.Response.StartAsync(token);

		while (!token.IsCancellationRequested)
		{
			NotificationEnvelope envelope;
			try
			{
				using var heartbeatTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
				heartbeatTimeout.CancelAfter(Heartbeat);
				envelope = await subscription.Reader.ReadAsync(heartbeatTimeout.Token);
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

			if (!token.IsCancellationRequested) await Send(context, "notification", envelope, token);
		}
	}

	internal static TimeSpan AndroidHeartbeat(int? seconds) => seconds is { } value
		? TimeSpan.FromSeconds(Math.Clamp(value, (int)Heartbeat.TotalSeconds, (int)MaxAndroidHeartbeat.TotalSeconds))
		: Heartbeat;

	internal static async Task StreamAndroid(HttpContext context, StateBroadcaster broadcaster,
		Func<AndroidStatus> readStatus, CancellationToken token, TimeSpan? heartbeat = null)
	{
		TimeSpan interval = heartbeat ?? Heartbeat;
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

			AndroidStatus current = readStatus();
			if (displayed is null || displayed.StatusLine != current.StatusLine
				|| displayed.Enabled != current.Enabled || displayed.InboxVersion != current.InboxVersion || pending.Count > 0)
			{
				await Send(context, "status", current, token);
				displayed = current;
				lastSent = System.Diagnostics.Stopwatch.GetTimestamp();
			}
			else if (System.Diagnostics.Stopwatch.GetElapsedTime(lastSent) >= interval)
			{
				await context.Response.WriteAsync(": heartbeat\n\n", token);
				await context.Response.Body.FlushAsync(token);
				lastSent = System.Diagnostics.Stopwatch.GetTimestamp();
			}
			if (!current.Enabled) return;

			foreach (NotificationEnvelope alert in pending)
				await Send(context, "notification", alert, token);

			if (alerts.Reader.TryPeek(out _)) continue;
			TimeSpan untilHeartbeat = interval - System.Diagnostics.Stopwatch.GetElapsedTime(lastSent);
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
