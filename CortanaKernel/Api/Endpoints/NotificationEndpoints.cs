using CortanaLib.Primitives;
using CortanaKernel.Application;
using CortanaKernel.Infrastructure.Ai;
using CortanaKernel.Infrastructure.Push;
using CortanaLib.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace CortanaKernel.Api.Endpoints;

public static class NotificationEndpoints
{
	public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
	{
		RouteGroupBuilder group = app.MapGroup("/notifications").WithTags("Notifications");

		group.MapPost("/incoming", (IncomingNotification body, NotificationService inbox, HttpRequest request) =>
				string.IsNullOrWhiteSpace(body.Type) ? ApiResults.BadRequest(request, "A notification type is required")
					: ApiResults.From(request, inbox.Send(new NotifyRequest(body.Message, NotificationSource.Jobs, body.Level, Type: body.Type))))
			.Access(ApiAccess.Sensitive).WithSummary("Posts a job update");

		group.MapGet("/inbox", (NotificationChannel? channel, NotificationService inbox) =>
				ApiResults.Json(new NotificationListResponse(inbox.Recent(300, channel))))
			.Access(ApiAccess.ReadOnly).WithSummary("Lists inbox notifications").Produces<NotificationListResponse>();

		group.MapDelete("/inbox/{id}/{version}", (string id, string version, NotificationService inbox, HttpRequest request) =>
				!IsNoticeId(id, version) ? ApiResults.BadRequest(request, "Invalid notification ID")
					: inbox.Dismiss(id, version) ? ApiResults.Message(request, "Dismissed")
					: ApiResults.Unavailable(request, "Could not save inbox"))
			.Access(ApiAccess.Sensitive);

		group.MapPost("/inbox/{id}/{version}/chat", async (string id, string version, NotificationService inbox, AiService ai,
				HttpRequest request, CancellationToken token) =>
				!IsNoticeId(id, version) ? ApiResults.BadRequest(request, "Invalid notification ID")
					: ApiResults.From(request, await ai.OpenNotification(id, version, inbox, token), _ => "Chat opened"))
			.WithMetadata(new ModuleAccess(AiModule.Key)).Access(ApiAccess.Sensitive).Produces<ConversationResponse>();

		group.MapGet("", (int? limit, NotificationService notifications, HttpRequest request) =>
			{
				IReadOnlyList<NotificationEntry> entries = notifications.Recent(limit ?? 200);
				string text = entries.Count == 0
					? "Nothing yet"
					: string.Join("\n", entries.Select(entry => $"{entry.Timestamp:HH:mm:ss} [{entry.Level}] {NotificationSettings.Label(entry.Source)}: {entry.Message}"));

				return ApiResults.Ok(request, text, new NotificationListResponse(entries));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Recent inbox notifications, newest first").Produces<NotificationListResponse>();

		group.MapGet("/status", (PushService service, HttpRequest request) =>
			{
				AndroidStatus status = service.ReadAndroidStatus();
				return ApiResults.Ok(request, status.StatusLine, status);
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Live status for the Android notification").Produces<AndroidStatus>();

		group.MapDelete("", (NotificationService notifications, HttpRequest request) =>
				notifications.Clear() ? ApiResults.Message(request, "Cleared") : ApiResults.Unavailable(request, "Could not save inbox"))
			.Access(ApiAccess.Sensitive).WithSummary("Empties the notification inbox");

		group.MapPost("", (NotifyRequest body, NotificationService notifications, HttpRequest request) =>
				ApiResults.From(request, notifications.Send(body)))
			.Access(ApiAccess.Sensitive).WithSummary("Sends a message through one delivery channel, or through all the enabled ones");

		RouteGroupBuilder push = app.MapGroup("/push").WithMetadata(new ModuleAccess(ModuleIds.Notifications)).WithTags("Push");

		push.MapGet("/key", (PushService service, HttpRequest request) =>
				service.PublicKey.Length > 0
					? ApiResults.Ok(request, service.PublicKey, new PushKeyResponse(service.PublicKey))
					: ApiResults.Unavailable(request, "Browser push keys are unavailable"))
			.Access(ApiAccess.ReadOnly).WithSummary("Public VAPID key a browser needs to subscribe").Produces<PushKeyResponse>();

		push.MapGet("", (PushService service, HttpRequest request) =>
			{
				string line = service.StatusLine();
				return ApiResults.Ok(request, $"{service.DeviceCount} browser(s) subscribed\nStatus line: {line}",
					new PushDevicesResponse(service.DeviceCount, line, DateTimeOffset.UtcNow));
			})
			.Access(ApiAccess.ReadOnly).WithSummary("How many browsers are subscribed and what the status line says")
			.Produces<PushDevicesResponse>();

		push.MapPost("", (PushDeviceRequest body, PushService service, HttpRequest request) =>
				ApiResults.From(request, service.Subscribe(body)))
			.Access(ApiAccess.Sensitive).WithSummary("Registers a browser for browser alerts");

		push.MapDelete("", ([FromBody] PushDeviceRequest body, PushService service, HttpRequest request) =>
				ApiResults.From(request, service.Unsubscribe(body.Endpoint)))
			.Access(ApiAccess.Sensitive).WithSummary("Removes a registered browser");

		push.MapPost("/test", async (PushService service, HttpRequest request, CancellationToken token) =>
			{
				WebPushReport report = await service.ShowMessage(new NotificationEntry(DateTimeOffset.Now, NotificationSource.Cortana,
					NotificationLevel.Info, "Reading you loud and clear.", "you asked for a test"), test: true, token: token);

				string outcome = $"Web Push accepted {report.Accepted} of {report.Attempted} requests. Confirm display on the receiving device";
				return report.Accepted > 0
					? ApiResults.Ok(request, outcome, new { report.Attempted, report.Accepted, Message = outcome })
					: ApiResults.Unavailable(request, outcome);
			})
			.Access(ApiAccess.Sensitive).WithSummary("Sends a test alert to every registered browser");
	}

	private static bool IsNoticeId(string id, string version) => Guid.TryParseExact(id, "N", out _) && Guid.TryParseExact(version, "N", out _);
}
