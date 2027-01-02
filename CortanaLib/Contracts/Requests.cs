using CortanaLib.Primitives;

namespace CortanaLib.Contracts;

public sealed record SwitchRequest(SwitchAction Action = SwitchAction.Toggle);

public sealed record SettingRequest(string Value);

public sealed record ComputerRequest(ComputerCommand Command, string Argument = "");

public sealed record RaspberryRequest(RaspberryCommand Command, string Argument = "");

public sealed record ServiceRequest(ServiceAction Action);

public sealed record NotifyRequest(
	string Message,
	NotificationSource Source = NotificationSource.Kernel,
	NotificationLevel Level = NotificationLevel.Critical,
	NotificationChannel? Channel = null,
	string? Type = null,
	NotificationCategory? Category = null,
	string? Reason = null,
	string? ContextRef = null,
	DateTimeOffset? ExpiresAt = null);

public sealed record WarningLevelRequest(NotificationLevel? Level);

public sealed record WakeOnLanRequest(string MacAddress, string? NetworkInterface = null);
