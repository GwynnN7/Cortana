using CortanaLib.Client;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaWeb.Services;

/// The dashboard's view of the Kernel
public sealed class CortanaState : BackgroundService
{
	private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
	private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
	private readonly ILogger<CortanaState> logger;
	private readonly CortanaClient _client;

	public CortanaState(ILogger<CortanaState> logger) : this(logger, CortanaClient.Default.As(CommandSurface.Web)) { }

	internal CortanaState(ILogger<CortanaState> logger, CortanaClient client)
	{
		this.logger = logger;
		_client = client;
	}

	private event Action? Changed;

	public CortanaSnapshot? Snapshot { get; private set; }

	public bool Online { get; private set; }

	public DateTimeOffset? LastUpdate { get; private set; }

	public IReadOnlyList<NotificationEntry> CachedNotifications { get; private set; } = [];

	public int UnreadCount => Snapshot?.UnreadNotifications ?? CachedNotifications.Count(entry => entry.IsUnread);

	public string? ActiveWarning => Snapshot?.ActiveWarning;

	private string? _cachedInboxVersion;
	private int _inboxFetchId;

	// ---------- projections ----------

	public DeviceView? Device(string device) => Snapshot?.Devices.FirstOrDefault(view => view.Device == device);

	public bool IsDeviceOn(string device) => Device(device)?.State == PowerState.On;

	public SensorView? Sensor(string sensor) => Snapshot?.Sensors.FirstOrDefault(view => view.Sensor == sensor);

	public bool IsSourceOnline(string source) => Source(source)?.State == SourceState.Online;

	public bool SourcesOnline => Snapshot?.Automation.SourcesOnline ?? false;

	public DesktopActivity? Activity => Snapshot?.Activity;

	public AutomationView Automation => Snapshot?.Automation ??
		new AutomationView(false, AutomationStatus.Off, TimeContext.Day, false, null, false, null, null, null, false, false, null, false, false, false);

	public string SettingValue(SettingKey setting) =>
		Snapshot?.Settings.FirstOrDefault(view => view.Setting == setting)?.Value ?? "-";

	public double SettingDecimal(SettingKey setting) =>
		double.TryParse(SettingValue(setting), System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : 0;

	public bool SettingEnabled(SettingKey setting) => SettingValue(setting) == nameof(PowerState.On);

	public string HostInfo(RaspberryInfo info)
	{
		RaspberryInfoView? entry = Snapshot?.Raspberry.FirstOrDefault(view => view.Info == info);
		return entry == null || entry.Value.Length == 0 ? "-" : $"{entry.Value}{entry.Unit}";
	}

	public bool ServiceRunning(ServiceId service) =>
		Snapshot?.Services.FirstOrDefault(view => view.Service == service)?.Running ?? false;

	public SourceView? Source(string source) =>
		(Snapshot?.Sources ?? []).FirstOrDefault(view => view.Id.Equals(source, StringComparison.OrdinalIgnoreCase));

	// ---------- commands ----------

	public Task<string> SwitchDevice(string device, SwitchAction action) => Act(() => _client.SwitchDevice(device, action));

	public Task<string> SetAutomation(SwitchAction action) => Act(() => _client.SetAutomation(action));

	public Task<string> SetSleepMode(SwitchAction action) => Act(() => _client.SetSleepMode(action));

	public Task<string> ReleaseHolds() => Act(() => _client.ReleaseHolds());

	public Task<string> SetSetting(SettingKey setting, string value) => Act(() => _client.SetSetting(setting, value));

	public Task<string> ComputerCommand(ComputerCommand command, string argument = "") => Act(() => _client.Computer(command, argument));

	/// Sends a computer command without modifying dashboard busy/banner state (used for live modal polling).
	public Task<Result<string>> ComputerCommandQuiet(ComputerCommand command, string argument = "") => _client.Computer(command, argument);

	public Task<string> WakeOnLan(string mac, string? networkInterface) => Act(() => _client.WakeOnLan(mac, networkInterface));

	public Task<string> RaspberryCommand(RaspberryCommand command, string argument = "") => Act(() => _client.Raspberry(command, argument));

	public Task<string> ControlService(ServiceId service, ServiceAction action) => Act(() => _client.ControlService(service, action));

	public Task<string> Journal(ServiceId service, int lines) => Text(_client.Journal(service, lines));

	public async Task<IReadOnlyList<JournalEntry>> StructuredJournal(ServiceId? service = null, int lines = 50) =>
		(await _client.StructuredJournal(service, lines)).Match(list => list.Entries, _ => []);

	public Task<string> Notify(NotificationChannel? channel, string message, NotificationLevel level = NotificationLevel.Warning, NotificationCategory category = NotificationCategory.Message) =>
		Text(_client.Notify(new NotifyRequest(message, NotificationSource.Kernel, level, channel, Category: category)));

	public async Task<IReadOnlyList<NotificationEntry>> Notifications(int limit = 200, NotificationChannel? channel = null) =>
		(await _client.Notifications(limit, channel)).Match(list => list.Entries, _ => []);

	public async Task<IReadOnlyList<NotificationEntry>> ActivityFeed(int limit = 100) =>
		(await _client.ActivityFeed(limit)).Match(list => list.Entries, _ => []);

	public async Task<string> MarkNotificationRead(string id, string version)
	{
		string text = await Text(_client.MarkNotificationRead(id, version));
		await RefreshInboxCacheAsync(force: true);
		return text;
	}

	public async Task<string> MarkAllNotificationsRead()
	{
		string text = await Text(_client.MarkAllNotificationsRead());
		await RefreshInboxCacheAsync(force: true);
		return text;
	}

	public Task<Result<ConversationResponse>> OpenNotificationChat(string id, string version) =>
		_client.OpenNotificationChat(id, version);

	public async Task<IReadOnlyList<ChannelRouteRule>> NotificationRouting() =>
		(await _client.NotificationRouting()).Match(list => list.Channels, _ => []);

	public Task<string> SaveNotificationRoute(ChannelRouteRule rule) => Act(() => _client.SaveNotificationRoute(rule));

	public async Task<string> DismissNotification(string id, string version)
	{
		string text = await Text(_client.DismissNotification(id, version));
		await RefreshInboxCacheAsync(force: true);
		return text;
	}

	public async Task<string> ClearNotifications()
	{
		string text = await Text(_client.ClearNotifications());
		await RefreshInboxCacheAsync(force: true);
		return text;
	}

	public async Task RefreshInboxCacheAsync(bool force = false)
	{
		string? version = Snapshot?.InboxVersion;
		if (!force && version is not null && version == _cachedInboxVersion) return;

		int request = Interlocked.Increment(ref _inboxFetchId);
		IReadOnlyList<NotificationEntry> entries = await Notifications(200);
		if (request != _inboxFetchId) return;

		CachedNotifications = entries;
		_cachedInboxVersion = Snapshot?.InboxVersion;
		Notify();
	}

	public async Task<IReadOnlyList<SourceView>> Sources() =>
		(await _client.Sources()).Match(list => list.Sources, _ => []);

	public async Task<IReadOnlyList<ChannelView>> Channels() =>
		(await _client.Channels()).Match(list => list.Channels, _ => []);

	public Task<Result<string>> RegisterDevice(VirtualDevice device) => ActResult(() => _client.RegisterDevice(device));

	public Task<Result<string>> RegisterSensor(VirtualSensor sensor) => ActResult(() => _client.RegisterSensor(sensor));

	public Task<Result<string>> RegisterComposite(Composite composite) => ActResult(() => _client.RegisterComposite(composite));

	public Task<string> Unregister(string id) => Act(() => _client.Unregister(id));

	public async Task<Registrations> Registered() =>
		(await _client.Registrations()).Match(value => value, _ => new Registrations([], [], []));

	public async Task<BindListResponse?> BindList() => (await _client.Binds()).Match<BindListResponse?>(list => list, _ => null);

	public async Task<WarningListResponse?> WarningList() => (await _client.Warnings()).Match<WarningListResponse?>(list => list, _ => null);

	public async Task<IReadOnlyList<Bind>> Binds() => (await _client.Binds()).Match(list => list.Binds, _ => []);

	public async Task<IReadOnlyList<BindStatusView>> BindStatus() => (await _client.Binds()).Match(list => list.Status, _ => []);

	public async Task<IReadOnlyList<string>> AdriftBinds() => (await _client.Binds()).Match(list => list.Adrift, _ => []);

	public async Task<IReadOnlyList<string>> AdriftWarnings() => (await _client.Warnings()).Match(list => list.Adrift, _ => []);

	public Task<string> RestoreBind(string id) => Act(() => _client.RestoreBind(id));

	public Task<string> RestoreWarning(string id) => Act(() => _client.RestoreWarning(id));

	public Task<Result<string>> SaveBind(Bind bind) => ActResult(() => _client.SaveBind(bind));

	public Task<string> DeleteBind(string id) => Act(() => _client.DeleteBind(id));

	public Task<Result<DashboardLayout>> Layout() => _client.Layout();

	public Task<Result<string>> SaveLayout(DashboardLayout layout) => _client.SaveLayout(layout);

	public Task<Result<CommandLayout>> CommandsLayout() => _client.CommandsLayout();

	public Task<Result<string>> SaveCommandsLayout(CommandLayout layout) => _client.SaveCommandsLayout(layout);

	public bool FeatureOn(string plugin) =>
		(Snapshot?.Plugins ?? []).FirstOrDefault(view => view.Id == plugin)?.Active ?? true;

	public bool ChannelEnabled(NotificationChannel channel) =>
		(Snapshot?.NotificationRoutes ?? []).FirstOrDefault(route => route.Channel == channel)?.Enabled ?? false;

	public Task<Result<IReadOnlyList<ModuleStatus>>> Modules() => _client.Modules();

	public Task<string> SwitchModule(string module, SwitchAction action) => Act(() => _client.SwitchModule(module, action));

	public bool ModuleEnabled(string id, SettingKey legacySetting) =>
		Snapshot?.Plugins.FirstOrDefault(module => module.Id == id)?.Active ?? SettingEnabled(legacySetting);

	public async Task<IReadOnlyList<WarningView>> Warnings() =>
		(await _client.Warnings()).Match(list => list.Warnings, _ => []);

	public Task<Result<string>> SaveWarning(Warning warning) => ActResult(() => _client.SaveWarning(warning));

	public Task<string> SetWarningLevel(string id, NotificationLevel level) => Text(_client.SetWarningLevel(id, level));

	public Task<string> DeleteWarning(string id) => Act(() => _client.DeleteWarning(id));

	public async Task<IReadOnlyList<MemoryEntry>> Memories() =>
		(await _client.Memories()).Match(list => list.Memories, _ => []);

	public Task<string> Remember(string text, MemoryKind kind) =>
		Text(_client.Remember(new RememberRequest(text, kind, "Web")));

	public Task<string> Forget(string id) => Text(_client.Forget(id));

	public Task<string> Ask(string message, string conversation) =>
		Text(_client.Ask(message, conversation, "Web"));

	public Task<Result<string>> AskStream(string message, string conversation, Func<string, Task> onChunk, CancellationToken token = default) =>
		_client.Ask(message, conversation, "Web", onChunk: onChunk, token: token);

	public Task<string> ResetChat(string conversation) => Text(_client.ResetConversation(conversation));

	public async Task<IReadOnlyList<ChatTurn>> ChatHistory(string conversation) =>
		(await _client.Conversation(conversation)).Match(view => view.Turns, _ => []);

	public async Task<IReadOnlyList<ConversationSummary>> Chats() =>
		(await _client.ChatList()).Match(list => list.Conversations, _ => []);

	public async Task<string?> NewChat() =>
		(await _client.NewChat()).Match(chat => (string?)chat.Conversation, _ => null);

	public async Task<IReadOnlyList<Note>> Notes() => (await _client.Notes()).Match(list => list.Notes, _ => []);

	public Task<string> WriteNote(string text, NoteKind kind) => Act(() => _client.WriteNote(new NoteRequest(text, kind, "web")));

	public Task<string> SettleNote(string id, bool done) => Act(() => _client.SettleNote(id, done));

	public Task<string> DropNote(string id) => Act(() => _client.DropNote(id));

	public Task<string> ClearNotes() => Act(() => _client.ClearNotes());

	public async Task<IReadOnlyList<ModelView>> Models() => (await _client.Models()).Match(list => list.Models, _ => []);

	public Task<string> SetModel(string model) => Text(_client.SetModel(model));

	public Task<Result<AiPromptListResponse>> Prompts() => _client.Prompts();

	public Task<Result<AiPromptView>> SetPrompt(AiPromptKey key, string prompt) => _client.SetPrompt(key, prompt);

	public Task<Result<AiPromptView>> ResetPrompt(AiPromptKey key) => _client.ResetPrompt(key);

	public async Task<IReadOnlyList<AiSettingView>> AiSettings() => (await _client.Tuning()).Match(list => list.Settings, _ => []);

	public Task<string> SetAiSetting(AiSettingKey setting, double value) => Text(_client.SetTuning(setting, value));

	public async Task<IReadOnlyList<ScheduleView>> Schedules() => (await _client.Schedules()).Match(list => list.Schedules, _ => []);

	public Task<string> CreateSchedule(CreateScheduleRequest request) => Text(_client.CreateSchedule(request));

	public Task<string> CommandSchedule(string id, string command) => Text(_client.CommandSchedule(id, command));

	public Task<string> DeleteSchedule(string id) => Text(_client.DeleteSchedule(id));


	public Task<Result<HistorySeries>> History(string metric, int hours, DateTimeOffset? until = null, CancellationToken token = default) =>
		_client.History(metric, hours, until, token);

	public Task<Result<HistoryInfoResponse>> HistoryInfo(CancellationToken token = default) => _client.HistoryInfo(token);

	public Task<string> PushKey() => Text(_client.PushKey());

	public Task<Result<string>> PushSubscribe(PushDeviceRequest device) => _client.PushSubscribe(device);

	public Task<string> PushUnsubscribe(string endpoint) => Text(_client.PushUnsubscribe(endpoint));

	public Task<string> PushTest() => Text(_client.PushTest());

	private static async Task<string> Text(Task<Result<string>> call) => (await call).Match(value => value, error => error);

	private async Task<Result<string>> ActResult(Func<Task<Result<string>>> call)
	{
		Result<string> result = await call();
		if (result.IsOk) await Refresh();
		return result;
	}

	private async Task<string> Act(Func<Task<Result<string>>> call)
	{
		string result = await Text(call());
		await Refresh();
		return result;
	}

	// ---------- live state ----------

	public IDisposable Subscribe(Action onChanged)
	{
		Changed += onChanged;
		return new Subscription(this, onChanged);
	}

	public async Task Refresh(CancellationToken token = default)
	{
		Result<CortanaSnapshot> snapshot = await _client.Snapshot(token);

		if (snapshot.IsOk) Apply(snapshot.Value);
		else
		{
			Online = false;
			Notify();
		}
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				await foreach (CortanaSnapshot snapshot in _client.SnapshotStream(stoppingToken)) Apply(snapshot);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (Exception ex)
			{
				logger.LogInformation("The event stream is unavailable ({Message}), falling back to polling", ex.Message);
			}

			if (!await PollUntilRetry(stoppingToken)) return;
		}
	}

	private async Task<bool> PollUntilRetry(CancellationToken token)
	{
		DateTime retryAt = DateTime.UtcNow.Add(ReconnectDelay);

		while (DateTime.UtcNow < retryAt)
		{
			try
			{
				await Refresh(token);
				await Task.Delay(PollInterval, token);
			}
			catch (OperationCanceledException)
			{
				return false;
			}
			catch (Exception ex)
			{
				logger.LogWarning("Refresh failed: {Message}", ex.Message);
			}
		}

		return true;
	}

	private void Apply(CortanaSnapshot snapshot)
	{
		bool inboxChanged = _cachedInboxVersion is null
			|| (snapshot.InboxVersion is not null && snapshot.InboxVersion != _cachedInboxVersion);
		Snapshot = snapshot;
		Online = true;
		LastUpdate = DateTimeOffset.Now;
		Notify();
		if (inboxChanged) _ = RefreshInboxCacheAsync();
	}

	private void Notify()
	{
		foreach (Action handler in Changed?.GetInvocationList().Cast<Action>() ?? [])
		{
			try
			{
				handler();
			}
			catch (Exception ex)
			{
				logger.LogDebug("A subscriber threw: {Message}", ex.Message);
			}
		}
	}

	private void Unsubscribe(Action onChanged) => Changed -= onChanged;

	private sealed class Subscription(CortanaState state, Action handler) : IDisposable
	{
		private bool _disposed;

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			state.Unsubscribe(handler);
		}
	}
}
