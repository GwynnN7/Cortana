using CortanaKernel.Domain.Activity;
using CortanaKernel.Infrastructure.Network;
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
	IntegrationHealth integrationHealth)
{
	public async Task<CortanaSnapshot> Build(CancellationToken token = default)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		IReadOnlyList<ServiceView> running = await services.All(token);

		IReadOnlyList<SourceView> sources = sensors.Sources();

		return new CortanaSnapshot(
			now,
			sources.Select(source => source.Id.Equals(SourceIds.Computer, StringComparison.OrdinalIgnoreCase) ? source with { Desktop = desktop.View } : source).ToArray(),
			devices.All(),
			sensors.All(),
			automation.View(),
			settings.All(),
			await devices.HostInformation(token),
			running,
			plugins.All(),
			activity.Current,
			integrationHealth.Status(running));
	}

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
