using System.Text.Json;
using CortanaKernel.Domain.Notifications;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Network;

/// Delivers Desktop-routed Kernel notifications to the connected CortanaDesktop agent with urgency mapping.
public sealed class DesktopNotificationSink(DesktopComputerEndpoint desktop) : INotificationSink
{
	public NotificationChannel Channel => NotificationChannel.Desktop;

	public async Task Deliver(NotificationEntry entry, bool silent = false, CancellationToken token = default)
	{
		if (!desktop.Connected) return;

		string urgency = silent
			? "low"
			: entry.Level switch
			{
				NotificationLevel.Critical => "critical",
				NotificationLevel.Warning => "normal",
				_ => "low"
			};

		string title = entry.Source == NotificationSource.Sensors
			? NotificationSettings.Label(entry.Source)
			: entry.EffectiveCategory == NotificationCategory.Message
				? "Cortana"
				: $"Cortana · {entry.EffectiveCategory}";

		string argument = JsonSerializer.Serialize(new { title, body = entry.Message, urgency }, CortanaEnvironment.WireJson);
		await desktop.Send(ComputerCommand.Notify, argument, token);
	}
}
