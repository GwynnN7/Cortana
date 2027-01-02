namespace CortanaLib.Primitives;

public static class NotificationSettings
{
	public const string AvailabilityTypePrefix = "availability:";

	public static string Label(NotificationSource source) => source switch
	{
		NotificationSource.Sensors => "Hardware",
		NotificationSource.Ai => "AI",
		NotificationSource.Jobs => "Job updates",
		_ => source.ToString()
	};

	public static string ChannelLabel(NotificationChannel channel) => channel switch
	{
		NotificationChannel.WebPush => "Web Push",
		_ => channel.ToString()
	};

	public static NotificationCategory DefaultCategory(NotificationSource source, NotificationLevel level) => source switch
	{
		NotificationSource.Warnings => NotificationCategory.Alert,
		NotificationSource.Sensors or NotificationSource.Service => NotificationCategory.System,
		NotificationSource.Devices => level >= NotificationLevel.Warning ? NotificationCategory.System : NotificationCategory.Activity,
		NotificationSource.Jobs => NotificationCategory.Job,
		NotificationSource.Cortana or NotificationSource.Kernel => NotificationCategory.Message,
		NotificationSource.Ai => level == NotificationLevel.Warning ? NotificationCategory.System : NotificationCategory.Message,
		NotificationSource.Schedule => level == NotificationLevel.Critical ? NotificationCategory.Message
			: level == NotificationLevel.Warning ? NotificationCategory.System
			: NotificationCategory.Activity,
		NotificationSource.Automation => level >= NotificationLevel.Warning ? NotificationCategory.System : NotificationCategory.Activity,
		NotificationSource.Sleep => NotificationCategory.Activity,
		_ => NotificationCategory.Activity
	};
}
