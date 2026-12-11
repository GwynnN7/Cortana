namespace CortanaLib.Primitives;

public static class NotificationSettings
{
	public const string AvailabilityTypePrefix = "availability:";

	public static string Label(NotificationSource source) => source == NotificationSource.Sensors ? "Hardware" : source.ToString();

	public static IReadOnlyDictionary<NotificationSource, SettingKey> Sources { get; } =
		new Dictionary<NotificationSource, SettingKey>
		{
			[NotificationSource.Kernel] = SettingKey.NotifyFromKernel,
			[NotificationSource.Devices] = SettingKey.NotifyFromDevices,
			[NotificationSource.Computer] = SettingKey.NotifyFromComputer,
			[NotificationSource.Sensors] = SettingKey.NotifyFromSensors,
			[NotificationSource.Motion] = SettingKey.NotifyFromMotion,
			[NotificationSource.Warnings] = SettingKey.NotifyFromWarnings,
			[NotificationSource.Automation] = SettingKey.NotifyFromAutomation,
			[NotificationSource.Sleep] = SettingKey.NotifyFromSleep,
			[NotificationSource.Schedule] = SettingKey.NotifyFromSchedule,
			[NotificationSource.Service] = SettingKey.NotifyFromService,
			[NotificationSource.Ai] = SettingKey.NotifyFromAi,
			[NotificationSource.Cortana] = SettingKey.NotifyFromCortana,
			[NotificationSource.Jobs] = SettingKey.NotifyFromJobs
		};
}
