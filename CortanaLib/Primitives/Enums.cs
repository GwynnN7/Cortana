namespace CortanaLib.Primitives;

public enum PowerState
{
	Off = 0,
	On = 1
}

public enum SwitchAction
{
	Off,
	On,
	Toggle
}

/// What automation is doing
public enum AutomationStatus
{
	Active,
	Holding,
	Idle,
	Off
}

public enum TimeContext
{
	Day,
	Night
}

public enum Location
{
	Orvieto,
	Pisa
}

public enum RaspberryInfo
{
	Temperature,
	Location,
	Gateway,
	PublicIp,
	Brightness
}

public enum RaspberryCommand
{
	Shutdown,
	Reboot,
	RunShellCommand,
	SetBrightness
}

public enum ComputerCommand
{
	Shutdown,
	Suspend,
	Reboot,
	Notify,
	SwapOS,
	RunShellCommand,
	LaunchApplication,
	CloseApplication,
	SetActivityDetail,
	PauseMedia,
	PlayMedia,
	Remind,
	KeepAwake,
	ListProcesses,
	InspectProcess,
	SetPollInterval,
	NextTrack,
	PreviousTrack,
	VolumeUp,
	VolumeDown,
	ToggleMute,
	ToggleMicMute,
	LockScreen
}

public enum ServiceId
{
	Kernel,
	Telegram,
	Discord,
	Web
}

public enum ServiceAction
{
	Start,
	Stop,
	Restart,
	Update
}

public enum NotificationLevel
{
	Info,
	Warning,
	Messages
}

public enum NotificationSource
{
	Kernel,
	Devices,
	Computer,
	Sensors,
	Motion,
	Warnings,
	Automation,
	Sleep,
	Schedule,
	Service,
	Ai,
	Cortana,
	Jobs
}

public enum NotificationChannel
{
	Web,
	Telegram,
	Discord,
	Android
}

/// Every persisted runtime setting the user can change
public enum SettingKey
{
	AutomationEnabled,
	MorningHour,
	NightHour,
	MotionTimeoutSeconds,
	ManualOverrideMinutes,
	SleepManualOverrideMinutes,
	SleepHoldMinutes,
	SleepEntryDelayMinutes,
	DaySleepMinutes,
	ComputerShutdownGraceSeconds,
	ComputerPollSeconds,
	NotifyWeb,
	NotifyTelegram,
	NotifyDiscord,
	SleepEnabled,
	WarningsEnabled,
	NotesEnabled,
	MemoryEnabled,
	HistoryEnabled,
	WrapupEnabled,
	VolitionEnabled,
	MorningGreetingEnabled,
	NotifyAndroid,
	NotificationsEnabled,
	NotifyFromKernel,
	NotifyFromDevices,
	NotifyFromComputer,
	NotifyFromSensors,
	NotifyFromMotion,
	NotifyFromWarnings,
	NotifyFromAutomation,
	NotifyFromSleep,
	NotifyFromSchedule,
	NotifyFromService,
	NotifyFromAi,
	NotifyFromCortana,
	NotifyFromJobs,
	HardwareOfflineLevel,
	HardwareOnlineLevel
}

public enum VideoQuality
{
	BestVideo,
	BestAudio,
	Balanced
}

/// Who asked for something, and through which surface
public enum CommandActor
{
	User,
	System
}

public enum CommandSurface
{
	Web,
	Telegram,
	Discord,
	Desktop,
	Api,
	Automation,
	Scheduler,
	Startup,
	Internal,
	Android
}
