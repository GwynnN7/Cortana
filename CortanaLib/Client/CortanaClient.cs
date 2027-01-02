using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaLib.Client;

/// The only way a client process talks to the Kernel. Wraps the public HTTP API and its two event streams.
public sealed class CortanaClient
{
	private const string Offline = "Cortana is offline";
	private const string TimedOut = "Cortana timed out waiting for a reply";

	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(40);
	private static readonly TimeSpan AiStreamIdleTimeout = TimeSpan.FromSeconds(120);
	private static readonly Lazy<CortanaClient> Shared = new(() => new CortanaClient(CortanaEnvironment.Require("CORTANA_API")));

	private readonly HttpClient _http;
	private readonly string? _apiKey;
	private CommandSurface _surface = CommandSurface.Api;

	public CortanaClient(string baseAddress, string? apiKey = null)
	{
		_http = new HttpClient
		{
			BaseAddress = new Uri(baseAddress.EndsWith('/') ? baseAddress : baseAddress + "/"),
			Timeout = Timeout.InfiniteTimeSpan
		};
		_apiKey = apiKey ?? CortanaEnvironment.Read("CORTANA_API_KEY");
	}

	public static CortanaClient Default => Shared.Value;

	/// Declares which client this is, so the Kernel can keep command origin meaningful
	public CortanaClient As(CommandSurface surface)
	{
		_surface = surface;
		return this;
	}

	// ---------- devices ----------

	public Task<Result<string>> SwitchDevice(string device, SwitchAction action) =>
		PostText($"devices/{device}", new SwitchRequest(action));

	public Task<Result<string>> Devices() => GetText("devices");

	// ---------- automation and sleep ----------

	public Task<Result<string>> SetAutomation(SwitchAction action) =>
		PostText("automation", new SwitchRequest(action));

	public Task<Result<string>> SetSleepMode(SwitchAction action) =>
		PostText("automation/sleep", new SwitchRequest(action));

	public Task<Result<string>> ReleaseHolds() => DeleteText("automation/holds");

	public Task<Result<AutomationDiagnostics>> Diagnostics() => GetJson<AutomationDiagnostics>("automation/diagnostics");

	// ---------- state ----------

	public Task<Result<CortanaSnapshot>> Snapshot(CancellationToken token = default) => GetJson<CortanaSnapshot>("snapshot", token);

	public IAsyncEnumerable<CortanaSnapshot> SnapshotStream(CancellationToken token = default) =>
		Stream<CortanaSnapshot>("events", token);

	public IAsyncEnumerable<NotificationEnvelope> NotificationStream(NotificationChannel channel, CancellationToken token = default) =>
		NotificationStream(channel, null, token);

	public IAsyncEnumerable<NotificationEnvelope> NotificationStream(NotificationChannel channel, DateTimeOffset? since, CancellationToken token = default) =>
		Stream<NotificationEnvelope>(
			since is { } from
				? $"events/notifications?channel={channel}&since={Uri.EscapeDataString(from.ToString("O"))}"
				: $"events/notifications?channel={channel}",
			token);

	// ---------- sensors and settings ----------

	public Task<Result<string>> Sensors() => GetText("sensors");

	public Task<Result<string>> Sensor(string sensor) => GetText($"sensors/{sensor}");

	public Task<Result<string>> Settings() => GetText("settings");

	public Task<Result<string>> SetSetting(SettingKey setting, string value) =>
		PostText($"settings/{setting}", new SettingRequest(value));

	// ---------- machines ----------

	public Task<Result<string>> Computer(ComputerCommand command, string argument = "") =>
		PostText("computer", new ComputerRequest(command, argument));

	public Task<Result<string>> Raspberry(RaspberryCommand command, string argument = "") =>
		PostText("raspberry", new RaspberryRequest(command, argument));

	public Task<Result<string>> WakeOnLan(string mac, string? networkInterface = null) =>
		PostText("utility/wake-on-lan", new WakeOnLanRequest(mac, networkInterface));

	public Task<Result<string>> RaspberryInfo(RaspberryInfo info) => GetText($"raspberry/{info}");

	public Task<Result<SourceView>> ComputerMetrics() => GetJson<SourceView>("metrics/computer");

	public Task<Result<SourceView>> RaspberryMetrics() => GetJson<SourceView>("metrics/raspberry");

	// ---------- services ----------

	public Task<Result<string>> Services() => GetText("services");

	public Task<Result<string>> ControlService(ServiceId service, ServiceAction action) =>
		PostText($"services/{service}", new ServiceRequest(action));

	public Task<Result<string>> Journal(ServiceId service, int lines = 100) =>
		GetText($"services/{service}/journal?lines={lines}");

	public Task<Result<JournalListResponse>> StructuredJournal(ServiceId? service = null, int lines = 50) =>
		GetJson<JournalListResponse>(service is { } target
			? $"services/{target}/journal?lines={lines}"
			: $"services/journal?lines={lines}");

	// ---------- schedules ----------

	public Task<Result<ScheduleListResponse>> Schedules() => GetJson<ScheduleListResponse>("schedules");

	public Task<Result<string>> SchedulesText() => GetText("schedules");

	public Task<Result<string>> CreateSchedule(CreateScheduleRequest request) => PostText("schedules", request);

	public Task<Result<string>> CommandSchedule(string id, string command) =>
		PostText($"schedules/{id}", new ScheduleCommandRequest(command));

	public Task<Result<string>> DeleteSchedule(string id) => DeleteText($"schedules/{id}");

	// ---------- ai ----------

	public Task<Result<string>> Ask(
		string message,
		string conversation,
		string author = "",
		bool remember = true,
		bool trusted = true,
		Func<string, Task>? onChunk = null,
		CancellationToken token = default) =>
		StreamAsk(new AskRequest(message, conversation, author, remember, trusted), onChunk, token);

	public Task<Result<string>> ResetConversation(string conversation) => DeleteText($"ai/{conversation}");

	public Task<Result<ConversationResponse>> Conversation(string conversation) =>
		GetJson<ConversationResponse>($"ai/{conversation}");

	/// The saved chats the phone app shows, newest first
	public Task<Result<ConversationListResponse>> ChatList() => GetJson<ConversationListResponse>("ai/conversations");

	/// An empty chat id that appears in the list once it has something in it
	public Task<Result<ConversationResponse>> NewChat() => PostJson<ConversationResponse>("ai/conversations", new { });

	// ---------- notes ----------

	public Task<Result<NoteListResponse>> Notes() => GetJson<NoteListResponse>("notes");

	public Task<Result<string>> WriteNote(NoteRequest note) => PostText("notes", note);

	public Task<Result<string>> SettleNote(string id, bool done) => PostText($"notes/{id}/{(done ? "done" : "open")}", new { });

	public Task<Result<string>> DropNote(string id) => DeleteText($"notes/{id}");

	public Task<Result<string>> ClearNotes() => DeleteText("notes");

	public Task<Result<ModelListResponse>> Models() => GetJson<ModelListResponse>("ai/models");

	public Task<Result<string>> ModelsText() => GetText("ai/models");

	public Task<Result<string>> SetModel(string model) => PostText("ai/model", new ModelRequest(model));

	public Task<Result<string>> Prompt() => GetText("ai/prompt");

	public Task<Result<string>> SetPrompt(string prompt) => PostText("ai/prompt", new PromptRequest(prompt));

	public Task<Result<string>> ResetPrompt() => DeleteText("ai/prompt");

	public Task<Result<AiPromptListResponse>> Prompts() => GetJson<AiPromptListResponse>("ai/settings/prompts");

	public Task<Result<AiPromptView>> SetPrompt(AiPromptKey key, string prompt) =>
		PostJson<AiPromptView>($"ai/settings/prompts/{key}", new PromptRequest(prompt));

	public Task<Result<AiPromptView>> ResetPrompt(AiPromptKey key) =>
		SendJson<AiPromptView>(HttpMethod.Delete, $"ai/settings/prompts/{key}", null, default);

	public Task<Result<AiSettingListResponse>> AiSettings() => GetJson<AiSettingListResponse>("ai/settings");

	public Task<Result<string>> AiSetting(AiSettingKey setting) => GetText($"ai/settings/{setting}");

	public Task<Result<string>> SetAiSetting(AiSettingKey setting, double value) =>
		PostText($"ai/settings/{setting}", new NumberRequest(value));

	// ---------- history ----------

	public Task<Result<HistorySeries>> History(string metric, int hours, DateTimeOffset? until = null, CancellationToken token = default) =>
		GetJson<HistorySeries>($"history/{metric}?hours={hours}" +
			(until is { } moment ? $"&until={Uri.EscapeDataString(moment.ToString("o"))}" : ""), token);

	public Task<Result<HistoryInfoResponse>> HistoryInfo(CancellationToken token = default) => GetJson<HistoryInfoResponse>("history", token);

	public Task<Result<DesktopSessions>> DesktopSessions(int days, string room = "temperature") =>
		GetJson<DesktopSessions>($"history/sessions?days={days}&room={Uri.EscapeDataString(room)}");

	public Task<Result<AnalysisResult>> Analyse(AnalysisRequest request) =>
		PostJson<AnalysisResult>("history/analysis", request);

	public Task<Result<SourceListResponse>> Sources() => GetJson<SourceListResponse>("sources");

	public Task<Result<ChannelListResponse>> Channels() => GetJson<ChannelListResponse>("channels");

	public Task<Result<Registrations>> Registrations() => GetJson<Registrations>("registrations");

	public Task<Result<string>> RegisterDevice(VirtualDevice device) => PostText("registrations/devices", device);

	public Task<Result<string>> RegisterSensor(VirtualSensor sensor) => PostText("registrations/sensors", sensor);

	public Task<Result<string>> RegisterComposite(Composite composite) => PostText("registrations/composites", composite);

	public Task<Result<string>> Unregister(string id) => DeleteText($"registrations/{id}");

	public Task<Result<BindListResponse>> Binds() => GetJson<BindListResponse>("binds");

	public Task<Result<string>> SaveBind(Bind bind) => PostText("binds", bind);

	public Task<Result<string>> DeleteBind(string id) => DeleteText($"binds/{id}");

	public Task<Result<string>> RestoreBind(string id) => PostText($"binds/{id}/restore", new { });

	public Task<Result<string>> RestoreWarning(string id) => PostText($"warnings/{id}/restore", new { });

	public Task<Result<DashboardLayout>> Layout() => GetJson<DashboardLayout>("layout");

	public Task<Result<string>> SaveLayout(DashboardLayout layout) => PostText("layout", layout);

	public Task<Result<CommandLayout>> CommandsLayout() => GetJson<CommandLayout>("layout/commands");

	public Task<Result<string>> SaveCommandsLayout(CommandLayout layout) => PostText("layout/commands", layout);

	public Task<Result<IReadOnlyList<ModuleStatus>>> Modules() => GetJson<IReadOnlyList<ModuleStatus>>("modules");

	public Task<Result<AiSettingListResponse>> Tuning() => GetJson<AiSettingListResponse>("settings/tuning");

	public Task<Result<string>> SetTuning(AiSettingKey setting, double value) =>
		PostText($"settings/tuning/{setting}", new NumberRequest(value));

	public Task<Result<string>> SwitchModule(string module, SwitchAction action) =>
		PostText($"modules/{Uri.EscapeDataString(module)}", new SwitchRequest(action));

	public async Task<Result<string>> ModulesText() =>
		(await Modules()).Map(modules => string.Join("\n", modules.Select(module => $"{module.Name} · {module.State}")));

	public Task<Result<PluginListResponse>> Plugins() => GetJson<PluginListResponse>("plugins");

	public Task<Result<string>> SwitchPlugin(string plugin, SwitchAction action) =>
		PostText($"plugins/{plugin}", new SwitchRequest(action));

	public Task<Result<string>> ReportBotHealth(BotHeartbeat heartbeat, CancellationToken token) =>
		PostText("plugins/bot-heartbeat", heartbeat, token);

	public Task<Result<WarningListResponse>> Warnings() => GetJson<WarningListResponse>("warnings");

	public Task<Result<string>> SaveWarning(Warning warning) => PostText("warnings", warning);

	public Task<Result<string>> SetWarningLevel(string id, NotificationLevel level) =>
		PostText($"warnings/{Uri.EscapeDataString(id)}/level", new WarningLevelRequest(level));

	public Task<Result<string>> DeleteWarning(string id) => DeleteText($"warnings/{id}");

	public Task<Result<SessionInsight>> Session(string metric, int hours = 12) =>
		GetJson<SessionInsight>($"history/{metric}/session?hours={hours}");

	public Task<Result<CorrelationResult>> Correlate(string metric, string against, int hours = 24) =>
		GetJson<CorrelationResult>($"history/{metric}/against/{against}?hours={hours}");

	public Task<Result<MemoryListResponse>> Memories() => GetJson<MemoryListResponse>("ai/memory");

	public Task<Result<string>> Remember(RememberRequest request) => PostText("ai/memory", request);

	public Task<Result<string>> Forget(string id) => DeleteText($"ai/memory/{id}");

	// ---------- notifications and push ----------

	public Task<Result<NotificationListResponse>> Notifications(int limit = 200, NotificationChannel? channel = null) =>
		GetJson<NotificationListResponse>(channel is { } target
			? $"notifications/inbox?channel={target}&limit={limit}"
			: $"notifications?limit={limit}");

	public Task<Result<NotificationListResponse>> ActivityFeed(int limit = 100) =>
		GetJson<NotificationListResponse>($"notifications/activity?limit={limit}");

	public Task<Result<string>> MarkNotificationRead(string id, string version) =>
		PostText($"notifications/inbox/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version)}/read");

	public Task<Result<string>> MarkAllNotificationsRead() => PostText("notifications/inbox/read-all");

	public Task<Result<ConversationResponse>> OpenNotificationChat(string id, string version) =>
		PostJson<ConversationResponse>($"notifications/inbox/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version)}/chat", new { });

	public Task<Result<NotificationRoutingResponse>> NotificationRouting() =>
		GetJson<NotificationRoutingResponse>("notifications/routing");

	public Task<Result<string>> SaveNotificationRoute(ChannelRouteRule rule) =>
		SendText(HttpMethod.Put, $"notifications/routing/{rule.Channel}", rule, default);

	public Task<Result<string>> DismissNotification(string id, string version) =>
		DeleteText($"notifications/inbox/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version)}");

	public Task<Result<string>> ClearNotifications() => DeleteText("notifications");

	public Task<Result<string>> Notify(NotifyRequest request) => PostText("notifications", request);

	public Task<Result<string>> Publish(IncomingNotification request) => PostText("notifications/incoming", request);

	public Task<Result<string>> PushKey() => GetText("push/key");

	public Task<Result<string>> PushSubscribe(PushDeviceRequest device) => PostText("push", device);

	public Task<Result<string>> PushUnsubscribe(string endpoint) =>
		DeleteText("push", new PushDeviceRequest(endpoint, "", ""));

	public Task<Result<string>> PushTest() => PostText("push/test");

	// ---------- transport ----------

	public Task<Result<string>> GetText(string route, CancellationToken token = default) =>
		SendText(HttpMethod.Get, route, null, token);

	public Task<Result<string>> PostText(string route, object? body = null, CancellationToken token = default) =>
		SendText(HttpMethod.Post, route, body ?? new { }, token);

	public Task<Result<string>> DeleteText(string route, object? body = null, CancellationToken token = default) =>
		SendText(HttpMethod.Delete, route, body, token);

	private HttpRequestMessage Build(HttpMethod method, string route, string accept, object? body)
	{
		var request = new HttpRequestMessage(method, route);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
		request.Headers.Add("X-Cortana-Surface", _surface.ToString());
		if (!string.IsNullOrEmpty(_apiKey)) request.Headers.Add("X-Api-Key", _apiKey);
		if (body != null)
			request.Content = new StringContent(JsonSerializer.Serialize(body, CortanaEnvironment.WireJson), Encoding.UTF8, "application/json");
		return request;
	}

	private async Task<Result<string>> SendText(HttpMethod method, string route, object? body, CancellationToken token, TimeSpan? limit = null)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(limit ?? RequestTimeout);

		try
		{
			using HttpRequestMessage request = Build(method, route, "text/plain", body);
			using HttpResponseMessage response = await _http.SendAsync(request, timeout.Token);

			string content = (await response.Content.ReadAsStringAsync(timeout.Token)).Trim();
			if (response.IsSuccessStatusCode) return Result.Ok(content);

			return Result.Fail<string>(content.Length > 0 ? content : $"Error {(int)response.StatusCode}");
		}
		catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
		{
			Log.Write("Client", $"{method} {route} timed out");
			return Result.Fail<string>(TimedOut);
		}
		catch (Exception ex)
		{
			Log.Write("Client", $"{method} {route} failed: {ex.Message}");
			return Result.Fail<string>(Offline);
		}
	}

	public async Task<Result<T>> GetJson<T>(string route, CancellationToken token = default) =>
		await SendJson<T>(HttpMethod.Get, route, null, token);

	public async Task<Result<T>> PostJson<T>(string route, object? body, CancellationToken token = default) =>
		await SendJson<T>(HttpMethod.Post, route, body ?? new { }, token);

	private async Task<Result<T>> SendJson<T>(HttpMethod method, string route, object? body, CancellationToken token)
	{
		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
			timeout.CancelAfter(RequestTimeout);

			using HttpRequestMessage request = Build(method, route, "application/json", body);
			using HttpResponseMessage response = await _http.SendAsync(request, timeout.Token);

			string payload = await response.Content.ReadAsStringAsync(timeout.Token);
			if (!response.IsSuccessStatusCode) return Result.Fail<T>(Detail(payload, (int)response.StatusCode));

			T? parsed = JsonSerializer.Deserialize<T>(payload, CortanaEnvironment.WireJson);
			return parsed is null ? Result.Fail<T>("Empty response") : Result.Ok(parsed);
		}
		catch (Exception ex)
		{
			Log.Write("Client", $"{method} {route} failed: {ex.Message}");
			return Result.Fail<T>(Offline);
		}
	}

	private static string Detail(string payload, int status)
	{
		try
		{
			ProblemResponse? problem = JsonSerializer.Deserialize<ProblemResponse>(payload, CortanaEnvironment.WireJson);
			if (!string.IsNullOrWhiteSpace(problem?.Detail)) return problem.Detail;
		}
		catch (JsonException) { }

		return $"Error {status}";
	}

	/// Server-sent events for POST /ai
	private async Task<Result<string>> StreamAsk(AskRequest body, Func<string, Task>? onChunk, CancellationToken token)
	{
		using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
		idle.CancelAfter(AiStreamIdleTimeout);

		try
		{
			using HttpRequestMessage request = Build(HttpMethod.Post, "ai", "text/event-stream", body);
			using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token);

			if (!response.IsSuccessStatusCode)
			{
				string payload = (await response.Content.ReadAsStringAsync(idle.Token)).Trim();
				string detail = Detail(payload, (int)response.StatusCode);
				return Result.Fail<string>(detail != $"Error {(int)response.StatusCode}" || payload.Length == 0 ? detail : payload);
			}

			await using Stream stream = await response.Content.ReadAsStreamAsync(idle.Token);
			using var reader = new StreamReader(stream);

			var accumulated = new StringBuilder();
			var eventName = "";
			string? data = null;

			while (!token.IsCancellationRequested)
			{
				idle.CancelAfter(AiStreamIdleTimeout);
				string? line = await reader.ReadLineAsync(idle.Token);
				if (line is null) break;

				if (line.StartsWith("event:", StringComparison.Ordinal))
				{
					eventName = line[6..].Trim();
				}
				else if (line.StartsWith("data:", StringComparison.Ordinal))
				{
					string chunk = line[5..].Trim();
					data = data is null ? chunk : $"{data}\n{chunk}";
				}
				else if (line.Length == 0 && data is not null)
				{
					string payload = data;
					string kind = eventName;
					eventName = "";
					data = null;

					if (kind == "delta")
					{
						AskDelta? delta = TryDeserialize<AskDelta>(payload);
						if (delta is { Text.Length: > 0 })
						{
							accumulated.Append(delta.Text);
							if (onChunk is not null) await onChunk(delta.Text);
						}
					}
					else if (kind == "done")
					{
						AskResponse? done = TryDeserialize<AskResponse>(payload);
						if (done is not null) return Result.Ok(done.Reply);
					}
					else if (kind == "error")
					{
						AskError? err = TryDeserialize<AskError>(payload);
						return Result.Fail<string>(!string.IsNullOrWhiteSpace(err?.Error) ? err.Error : "Request failed");
					}
				}
			}

			string partial = accumulated.ToString().Trim();
			return partial.Length > 0 ? Result.Ok(partial) : Result.Fail<string>(Offline);
		}
		catch (OperationCanceledException) when (idle.IsCancellationRequested && !token.IsCancellationRequested)
		{
			Log.Write("Client", "POST ai timed out");
			return Result.Fail<string>(TimedOut);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			Log.Write("Client", $"POST ai failed: {ex.Message}");
			return Result.Fail<string>(Offline);
		}
	}

	private static T? TryDeserialize<T>(string json)
	{
		try
		{
			return JsonSerializer.Deserialize<T>(json, CortanaEnvironment.WireJson);
		}
		catch (JsonException ex)
		{
			Log.Write("Client", $"Dropping malformed event: {ex.Message}");
			return default;
		}
	}

	/// Server-sent events
	private async IAsyncEnumerable<T> Stream<T>(string route, [EnumeratorCancellation] CancellationToken token)
	{
		using HttpRequestMessage request = Build(HttpMethod.Get, route, "text/event-stream", null);
		using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
		response.EnsureSuccessStatusCode();

		await using Stream body = await response.Content.ReadAsStreamAsync(token);
		using var reader = new StreamReader(body);

		while (!token.IsCancellationRequested)
		{
			string? line = await reader.ReadLineAsync(token);
			if (line == null) yield break;
			if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

			T? parsed;
			try
			{
				parsed = JsonSerializer.Deserialize<T>(line[5..].Trim(), CortanaEnvironment.WireJson);
			}
			catch (JsonException ex)
			{
				Log.Write("Client", $"Dropping malformed event: {ex.Message}");
				continue;
			}

			if (parsed != null) yield return parsed;
		}
	}
}
