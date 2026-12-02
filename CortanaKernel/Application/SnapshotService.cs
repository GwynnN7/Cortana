using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Settings;
using CortanaKernel.Infrastructure.Network;
using CortanaKernel.Domain.Automation;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

/// Builds the read model
public sealed class SnapshotService(
	DeviceService devices,
	SensorService sensors,
	AutomationService automation,
	SettingsService settings,
	ServiceControlService services,
	PluginService plugins,
	ActivityRegistry activity,
	DesktopComputerEndpoint desktop,
	IntegrationHealth integrationHealth,
	WarningStore warnings,
	WarningState warningState,
	SettingsStore flags,
	IEventBus bus)
{
	private readonly MoodAttention _attention = new();

	private MoodStatus Evaluate(MoodInput input, IReadOnlyList<ServiceView> running, IReadOnlyList<SourceView> sources)
	{
		var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (flags.Flag(SettingKey.WarningsEnabled))
		{
			foreach (Warning warning in warnings.All().Where(warning => warning.Enabled && warningState.IsActive(warning.Id))
				.OrderByDescending(warning => warning.Level))
				current[$"warning:{warning.Id}"] = string.IsNullOrWhiteSpace(warning.Message) ? warning.Name : warning.Message;
		}

		foreach (ServiceView service in running.Where(service => !service.Running && service.Service is ServiceId.Kernel or ServiceId.Web))
			current[$"service:{service.Service}"] = $"{service.Service} service is down";

		foreach (SourceView source in sources.Where(source => source.Kind != SourceKind.Computer && source.State != SourceState.Online))
			current[$"source:{source.Id}"] = $"{source.Name} stopped reporting";

		if (sensors.Value("pi_disk") is >= 90 and var used)
			current["disk:pi"] = $"Raspberry Pi disk is {used:F0}% full";

		IReadOnlyList<MoodConcern> concerns = _attention.Update(current);
		if (!input.SleepMode && concerns.FirstOrDefault(concern => !concern.Acknowledged) is { } attention)
			return new MoodStatus(CortanaLib.Primitives.Mood.Worried, "Worried", attention.Reason, concerns);

		Mood mood = MoodRules.NonWorried(input);
		return new MoodStatus(mood, MoodRules.Label(mood, input), MoodRules.Explain(mood, input), concerns);
	}

	public async Task Acknowledge(string id, CancellationToken token)
	{
		await CurrentMood(token);
		if (_attention.Acknowledge(id))
			bus.Publish(new MoodAttentionChanged(DateTimeOffset.Now));
	}

	public async Task<CortanaSnapshot> Build(CancellationToken token = default)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		IReadOnlyList<ServiceView> running = await services.All(token);

		IReadOnlyList<SourceView> sources = sensors.Sources();
		MoodStatus mood = Evaluate(Situation(now), running, sources);

		return new CortanaSnapshot(
			now,
			mood.Mood,
			mood.Reason,
			sources.Select(source => source.Id.Equals(SourceIds.Computer, StringComparison.OrdinalIgnoreCase) ? source with { Desktop = desktop.View } : source).ToArray(),
			devices.All(),
			sensors.All(),
			automation.View(),
			settings.All(),
			await devices.HostInformation(token),
			running,
			plugins.All(),
			activity.Current,
			integrationHealth.Status(running),
			mood.Label,
			mood.Concerns);
	}

	private MoodInput Situation(DateTimeOffset now)
	{
		AutomationView view = automation.View();

		return new MoodInput(
			view.SleepMode,
			devices.ComputerConnected,
			sensors.Value("pc_cpu") ?? 0,
			view.MotionActive,
			view.LastMotionAt,
			activity.Current?.Category,
			activity.Current?.Fullscreen ?? false,
			activity.Current is { } busy && (busy.Fullscreen || busy.Category == ActivityCategory.Gaming),
			sensors.SeenAt(SourceIds.Computer),
			now);
	}

	public async Task<MoodStatus> CurrentMood(CancellationToken token = default)
	{
		IReadOnlyList<ServiceView> running = await services.All(token);
		return Evaluate(Situation(DateTimeOffset.Now), running, sensors.Sources());
	}

	public async Task<Mood> Mood(CancellationToken token = default) => (await CurrentMood(token)).Mood;

	public async Task<string> MoodReason(CancellationToken token = default) => (await CurrentMood(token)).Reason;

	public string Doing()
	{
		DesktopActivity? current = activity.Current;
		if (current is null) return "";

		string focus = current switch
		{
			{ Locked: true } => "gwynn7 is away, the desk is locked.",
			{ Category: ActivityCategory.Gaming, Fullscreen: true } => "gwynn7 is in a fullscreen game, so keep it short and do not interrupt.",
			{ Category: ActivityCategory.Media, Fullscreen: true } => "gwynn7 is watching something fullscreen, so keep it short.",
			{ Category: ActivityCategory.Idle } => "",
			{ Category: var category } => $"gwynn7 is at the computer, {category.ToString().ToLowerInvariant()}."
		};

		if (current.Playing is not { Paused: false } track) return focus;

		string music = track switch
		{
			{ Title.Length: > 0, Artist.Length: > 0 } => $" {track.Title} by {track.Artist} is playing.",
			{ Title.Length: > 0 } => $" {track.Title} is playing.",
			_ => " Music is playing."
		};

		return focus + music;
	}

	public AutomationDiagnostics Diagnostics(IReadOnlyList<NotificationEntry> recent) => new(
		automation.View(),
		automation.Engine.LastDecision,
		sensors.Sources(),
		devices.All(),
		sensors.All(),
		settings.All(),
		automation.Engine.Decisions,
		recent);
}
