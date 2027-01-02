using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Infrastructure.Network;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Application;

/// Builds the read model
public sealed class SnapshotService(
	Lazy<DeviceService> devices,
	Lazy<SensorService> sensors,
	Lazy<AutomationService> automation,
	SettingsService settings,
	ServiceControlService services,
	KernelModules modules,
	ActivityRegistry activity,
	DesktopComputerEndpoint desktop,
	IntegrationHealth integrationHealth,
	NotificationLog? notifications = null,
	StatusLineService? statusLine = null,
	NotificationRoutingStore? routing = null)
{
	public async Task<CortanaSnapshot> Build(CancellationToken token = default)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		IReadOnlyList<ServiceView> running = await services.All(token);

		using KernelModules.Lease? fabric = modules.TryAcquire(ModuleIds.Fabric);
		bool hardware = fabric is not null;
		IReadOnlyList<SourceView> sources = hardware ? sensors.Value.Sources() : [];

		return new CortanaSnapshot(
			now,
			sources.Select(source => source.Id.Equals(SourceIds.Computer, StringComparison.OrdinalIgnoreCase) ? source with { Desktop = desktop.View } : source).ToArray(),
			hardware ? devices.Value.All() : [],
			hardware ? sensors.Value.All() : [],
			modules.IsEnabled(ModuleIds.Automation) ? automation.Value.View() : AutomationService.DisabledView,
			settings.All(),
			hardware ? devices.Value.CachedHostInformation() : [],
			running,
			modules.Views(),
			hardware ? activity.Current : null,
			integrationHealth.Status(running),
			notifications?.Version,
			notifications?.UnreadCount ?? 0,
			statusLine?.ActiveWarningText(),
			routing?.All());
	}

	public string Doing()
	{
		DesktopActivity? current = modules.IsEnabled(ModuleIds.Fabric) ? activity.Current : null;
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

	public AutomationDiagnostics Diagnostics(IReadOnlyList<NotificationEntry> recent)
	{
		using KernelModules.Lease? fabric = modules.TryAcquire(ModuleIds.Fabric);
		bool hardware = fabric is not null;
		return new AutomationDiagnostics(automation.Value.View(), automation.Value.Engine.LastDecision,
			hardware ? sensors.Value.Sources() : [], hardware ? devices.Value.All() : [], hardware ? sensors.Value.All() : [],
			settings.All(), automation.Value.Engine.Decisions, recent);
	}
}
