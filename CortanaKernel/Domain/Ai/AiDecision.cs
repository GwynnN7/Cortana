using System.Text;
using CortanaLib.Contracts;

namespace CortanaKernel.Domain.Ai;

public abstract record DecisionQuestion(string Instructions);

public sealed record NoulDecisionQuestion(
	string Instructions,
	string? TrueDescription = null,
	string? FalseDescription = null) : DecisionQuestion(Instructions);

public sealed record ChoiceDecisionQuestion(
	string Instructions,
	IReadOnlyDictionary<string, string> Criteria) : DecisionQuestion(Instructions);

public sealed record DecisionRequest(
	string Input,
	IReadOnlyDictionary<string, DecisionQuestion> Questions);

public sealed record DecisionAnswer(
	double Probability,
	double Confidence,
	string? Choice = null);

public sealed record DecisionResult(IReadOnlyDictionary<string, DecisionAnswer> Answers)
{
	public double? Noul(string key) =>
		Answers.TryGetValue(key, out DecisionAnswer? answer) ? answer.Probability : null;

	public (string Option, double Confidence)? Choice(string key) =>
		Answers.TryGetValue(key, out DecisionAnswer? answer) && answer.Choice is { Length: > 0 } option
			? (option, answer.Confidence)
			: null;
}

public interface IDecisionClient
{
	bool IsConfigured { get; }
	Task<DecisionResult?> Decide(DecisionRequest request, CancellationToken token = default);
}

public sealed record DecisionProbe(
	DecisionRequest Request,
	IReadOnlyDictionary<string, string> DeviceKeys);

public sealed record AiRoutePlan(
	AiToolCall? FastCall,
	IReadOnlyDictionary<string, AiCapability> Tools);

/// Single-pass routing and tool-pruning rules backed by calibrated decision probabilities.
public static class AiDecisionPolicy
{
	public const double FastConfidence = 0.85;
	public const double DestructiveConfidence = 0.95;
	public const double MemoryStateBypass = 0.25;
	public const double ToolKeepThreshold = 0.20;

	public const string RouteKey = "route";
	public const string SingleIntentKey = "is_single_intent";
	public const string UserStateKey = "mentions_user_state";
	public const string FastTargetKey = "fast_target";
	public const string DeviceKey = "device";
	public const string SwitchActionKey = "switch_action";
	public const string ComputerCommandKey = "computer_command";

	public const string GroupHouse = "needs_house";
	public const string GroupComputer = "needs_computer";
	public const string GroupHistory = "needs_history";
	public const string GroupSchedules = "needs_schedules";
	public const string GroupNotes = "needs_notes";
	public const string GroupMemoryVolition = "needs_memory_volition";
	public const string GroupNotifications = "needs_notifications";

	private static readonly HashSet<string> ActionTargets =
	[
		"switch_device",
		"set_sleep_mode",
		"set_automation",
		"resume_automation",
		"unquiet",
		"computer_command"
	];

	private static readonly HashSet<string> QueryTargets =
	[
		"get_house_state",
		"get_devices",
		"get_sensors",
		"get_automation_state",
		"get_computer_status",
		"get_raspberry_status"
	];

	private static readonly HashSet<string> DestructiveComputerCommands =
	[
		"Shutdown",
		"Suspend",
		"Reboot",
		"SwapOS"
	];

	private static readonly IReadOnlyDictionary<string, string> ToolGroups = new Dictionary<string, string>(StringComparer.Ordinal)
	{
		["GetHouseState"] = GroupHouse,
		["GetDevices"] = GroupHouse,
		["GetSensors"] = GroupHouse,
		["SwitchDevice"] = GroupHouse,
		["GetAutomationState"] = GroupHouse,
		["ExplainAutomation"] = GroupHouse,
		["SetSleepMode"] = GroupHouse,
		["ResumeAutomation"] = GroupHouse,
		["SetAutomation"] = GroupHouse,
		["GetSettings"] = GroupHouse,
		["ChangeSetting"] = GroupHouse,

		["GetComputerStatus"] = GroupComputer,
		["ListDesktopProcesses"] = GroupComputer,
		["InspectDesktopProcess"] = GroupComputer,
		["CloseDesktopProcess"] = GroupComputer,
		["CommandComputer"] = GroupComputer,
		["GetRaspberryStatus"] = GroupComputer,
		["RunShellCommandOnRaspberry"] = GroupComputer,
		["GetServices"] = GroupComputer,
		["ControlService"] = GroupComputer,

		["SummariseHistory"] = GroupHistory,
		["CompareToUsualDay"] = GroupHistory,
		["CorrelateRoomAndDesk"] = GroupHistory,
		["CompareDuringActivity"] = GroupHistory,
		["ThisSession"] = GroupHistory,
		["CompareToUsual"] = GroupHistory,
		["AnalyseHistory"] = GroupHistory,

		["GetSchedules"] = GroupSchedules,
		["CreateSchedule"] = GroupSchedules,
		["DeleteSchedule"] = GroupSchedules,

		["WriteNote"] = GroupNotes,
		["ReadNotes"] = GroupNotes,
		["SettleNote"] = GroupNotes,

		["Remember"] = GroupMemoryVolition,
		["Forget"] = GroupMemoryVolition,
		["Recall"] = GroupMemoryVolition,
		["Quiet"] = GroupMemoryVolition,
		["Unquiet"] = GroupMemoryVolition,

		["GetRecentEvents"] = GroupNotifications,
		["GetNotificationInbox"] = GroupNotifications,
		["DismissNotification"] = GroupNotifications,
		["SendNotification"] = GroupNotifications
	};

	private static readonly IReadOnlyDictionary<string, (string Instructions, string TrueDesc, string FalseDesc)> GroupPrompts =
		new Dictionary<string, (string, string, string)>(StringComparer.Ordinal)
		{
			[GroupHouse] = (
				"Could answering the latest message require checking or controlling home devices, sensors, automation, sleep mode, or house settings?",
				"Involves devices, lights, room sensors, sleep mode, automation rules, overrides, or automation settings.",
				"Unrelated to home devices, sensors, automation, or settings."),
			[GroupComputer] = (
				"Could answering the latest message require checking or controlling the desktop computer, Raspberry Pi, running processes, shell commands, or Cortana services?",
				"Involves the PC/desktop, apps, media playback, power state, Raspberry Pi, shell commands, or system services.",
				"Unrelated to the desktop computer, Raspberry Pi, or services."),
			[GroupHistory] = (
				"Could answering the latest message require historical data, trends, averages, correlations, or comparing today against usual patterns?",
				"Asks about past hours/days, trends, highs/lows, correlations, session duration, or whether something is unusual.",
				"Does not need recorded history or statistical comparisons."),
			[GroupSchedules] = (
				"Could answering the latest message require viewing, creating, or deleting schedules, timers, delayed actions, or event-triggered hooks?",
				"Mentions doing something later, in N minutes, at a specific time/day, repeatedly, or when an event occurs, or managing existing schedules.",
				"No scheduling, timers, or delayed/recurring actions."),
			[GroupNotes] = (
				"Could answering the latest message require saving, listing, or completing notes, tasks, feature ideas, or links?",
				"Asks to write down a note/task/idea, check open notes, or mark a note done/reopen it.",
				"Not about notes or tasks."),
			[GroupMemoryVolition] = (
				"Could answering the latest message require remembering, forgetting, or recalling personal facts/preferences/location state, or muting/unmuting Cortana's unsolicited messages?",
				"Shares personal facts, preferences, whereabouts/plans, asks to remember/forget/recall something, or asks Cortana to stay quiet/speak again.",
				"No personal memory update/lookup and no quiet/unquiet request."),
			[GroupNotifications] = (
				"Could answering the latest message require reading recent events/logs, listing or dismissing inbox notifications, or sending a notification?",
				"Mentions notifications, inbox items, recent events/logs, or sending an alert/message to another channel.",
				"Unrelated to notifications or event logs.")
		};

	public static DecisionProbe? Build(
		IReadOnlyList<ChatMessage> history,
		string message,
		IReadOnlyDictionary<string, AiCapability> tools,
		IReadOnlyList<DeviceView> devices,
		bool checkUserState)
	{
		if (string.IsNullOrWhiteSpace(message) || tools.Count == 0) return null;

		var questions = new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal);
		var deviceKeys = new Dictionary<string, string>(StringComparer.Ordinal);

		var targetCriteria = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["none"] = "No single fast-path action or status check applies; use the full assistant."
		};

		bool canSwitch = tools.ContainsKey("SwitchDevice") && devices.Count is > 0 and <= 254;
		bool hasAction = false;
		bool hasQuery = false;

		if (canSwitch)
		{
			targetCriteria["switch_device"] = "Turn a registered home device on, off, or toggle it.";
			hasAction = true;
		}
		if (tools.ContainsKey("SetSleepMode"))
		{
			targetCriteria["set_sleep_mode"] = "Turn sleep mode on, off, or toggle it.";
			hasAction = true;
		}
		if (tools.ContainsKey("SetAutomation"))
		{
			targetCriteria["set_automation"] = "Turn autonomous house automation on, off, or toggle it.";
			hasAction = true;
		}
		if (tools.ContainsKey("ResumeAutomation"))
		{
			targetCriteria["resume_automation"] = "Cancel a manual hold and let automation resume control immediately.";
			hasAction = true;
		}
		if (tools.ContainsKey("Unquiet"))
		{
			targetCriteria["unquiet"] = "End a quiet period and allow Cortana to speak unprompted again.";
			hasAction = true;
		}
		if (tools.ContainsKey("CommandComputer"))
		{
			targetCriteria["computer_command"] = "Run a single parameterless desktop PC command: shutdown, suspend, reboot, swap OS, pause media, or play media. Never for commands with arguments (shell, launch/close app, notify, keep awake, list processes).";
			hasAction = true;
		}

		if (tools.ContainsKey("GetHouseState"))
		{
			targetCriteria["get_house_state"] = "Check overall current house state (devices, sensors, and automation together).";
			hasQuery = true;
		}
		if (tools.ContainsKey("GetDevices"))
		{
			targetCriteria["get_devices"] = "Check the current On/Off power state of home devices.";
			hasQuery = true;
		}
		if (tools.ContainsKey("GetSensors"))
		{
			targetCriteria["get_sensors"] = "Check current live sensor readings (temperature, humidity, CO2, motion, light, etc.).";
			hasQuery = true;
		}
		if (tools.ContainsKey("GetAutomationState"))
		{
			targetCriteria["get_automation_state"] = "Check current automation status, sleep mode, day/night context, or motion state.";
			hasQuery = true;
		}
		if (tools.ContainsKey("GetComputerStatus"))
		{
			targetCriteria["get_computer_status"] = "Check whether the desktop computer is online and its current status/readings.";
			hasQuery = true;
		}
		if (tools.ContainsKey("GetRaspberryStatus"))
		{
			targetCriteria["get_raspberry_status"] = "Check the Raspberry Pi status and current readings.";
			hasQuery = true;
		}

		if (hasAction || hasQuery)
		{
			var routeCriteria = new Dictionary<string, string>(StringComparer.Ordinal)
			{
				["complex"] = "Anything requiring conversation, explanation, opinion, multiple distinct requests, history/trend/usual comparisons, diagnosing why automation did something, scheduling/timers, notes, memory updates, settings changes, Raspberry shell commands, parameterized desktop commands (shell, launch/close app, notify, keep awake, list processes), service/notification management, or ambiguous/hypothetical remarks."
			};
			if (hasAction)
				routeCriteria["fast_action"] = "A single direct, unambiguous command to switch a device, change sleep mode, change/resume automation, unquiet Cortana, or run a single parameterless desktop PC command (shutdown, suspend, reboot, swap OS, pause media, play media).";
			if (hasQuery)
				routeCriteria["fast_query"] = "A single direct factual lookup of current live state (devices, sensors, house overview, automation/sleep state, desktop status, or Raspberry Pi status) with no history, comparison, or explanation of causes.";

			questions[RouteKey] = new ChoiceDecisionQuestion(
				"Decide how to handle ONLY the latest user message, using conversation history only to resolve pronouns or follow-up references (such as 'turn it off', 'spegnila', 'and the temperature?').",
				routeCriteria);

			questions[SingleIntentKey] = new NoulDecisionQuestion(
				"Does the latest user message contain ONLY one simple direct command or one simple live status lookup, with no secondary request, follow-up question, or conversational topic attached?",
				"One simple direct command or status lookup only (e.g. 'accendi la luce', 'spegnila', 'quanti gradi ci sono?', 'metti in pausa la musica').",
				"Multiple requests, conditional/delayed timing, a 'why' diagnostic question, chat/advice, or hypothetical/joking phrasing.");

			questions[FastTargetKey] = new ChoiceDecisionQuestion(
				"If the latest user message is a single simple fast-path action or live status check, which exact operation matches it? Otherwise pick 'none'.",
				targetCriteria);

			if (canSwitch)
			{
				var deviceCriteria = new Dictionary<string, string>(StringComparer.Ordinal)
				{
					["none"] = "No registered device is targeted by the latest message."
				};

				for (var i = 0; i < devices.Count; i++)
				{
					DeviceView view = devices[i];
					string label = string.IsNullOrWhiteSpace(view.Name) ? view.Device : view.Name;
					string key = UniqueKey(label, i, deviceCriteria);
					deviceKeys[key] = view.Device;
					deviceCriteria[key] = $"{label} (currently {view.State})";
				}

				questions[DeviceKey] = new ChoiceDecisionQuestion(
					"If the latest message asks to switch a registered device (matching any language, synonyms like 'luce'/'light' for Lamp or 'pc' for Computer, and pronoun follow-ups like 'spegnila' or 'turn it on'), which device is targeted? Otherwise pick 'none'.",
					deviceCriteria);
			}

			if (canSwitch || tools.ContainsKey("SetSleepMode") || tools.ContainsKey("SetAutomation"))
			{
				questions[SwitchActionKey] = new ChoiceDecisionQuestion(
					"If the latest message asks to switch a device, sleep mode, or automation, which action is requested? Otherwise pick 'none'.",
					new Dictionary<string, string>(StringComparer.Ordinal)
					{
						["none"] = "No On, Off, or Toggle action is requested.",
						["On"] = "Turn on, switch on, enable, or activate.",
						["Off"] = "Turn off, switch off, disable, or deactivate.",
						["Toggle"] = "Toggle or invert the current state."
					});
			}

			if (tools.ContainsKey("CommandComputer"))
			{
				questions[ComputerCommandKey] = new ChoiceDecisionQuestion(
					"If the latest message asks for a single parameterless desktop PC command, which exact command is requested? Pick 'none' for any command requiring arguments (shell, launch/close app, notify, keep awake, list processes) or if no desktop command is requested.",
					new Dictionary<string, string>(StringComparer.Ordinal)
					{
						["none"] = "No parameterless desktop command requested, or the command needs arguments.",
						["Shutdown"] = "Shut down or power off the desktop computer.",
						["Suspend"] = "Suspend or put the desktop computer to sleep.",
						["Reboot"] = "Reboot or restart the desktop computer.",
						["SwapOS"] = "Reboot the desktop computer into the other installed operating system (e.g. Windows or Linux).",
						["PauseMedia"] = "Pause currently playing music or media on the desktop computer.",
						["PlayMedia"] = "Play or resume music or media on the desktop computer."
					});
			}
		}

		if (checkUserState)
		{
			questions[UserStateKey] = new NoulDecisionQuestion(
				"Does the latest user message state or update where the owner (gwynn7) is, where he is going, whether he just arrived/returned home, or personal plans/status that should be remembered?",
				"Mentions leaving, going out, arriving/returning home, being away, working late, or a personal plan/status (e.g. 'sono tornato, accendi la luce', 'esco adesso').",
				"A plain command or status check with no personal whereabouts, arrival/departure, or plans.");
		}

		foreach (string group in tools.Keys.Select(GroupOf).OfType<string>().Distinct(StringComparer.Ordinal))
		{
			if (!GroupPrompts.TryGetValue(group, out (string Instructions, string TrueDesc, string FalseDesc) prompt)) continue;
			questions[group] = new NoulDecisionQuestion(prompt.Instructions, prompt.TrueDesc, prompt.FalseDesc);
		}

		if (questions.Count == 0) return null;

		return new DecisionProbe(new DecisionRequest(FormatInput(history, message), questions), deviceKeys);
	}

	public static AiRoutePlan Plan(
		DecisionResult? result,
		DecisionProbe probe,
		IReadOnlyDictionary<string, AiCapability> tools,
		bool hasNotificationContext = false)
	{
		if (result is null) return new AiRoutePlan(null, tools);

		AiToolCall? fast = TryFastCall(result, probe, tools);
		if (fast is not null) return new AiRoutePlan(fast, tools);

		return new AiRoutePlan(null, PruneTools(result, tools, hasNotificationContext));
	}

	private static AiToolCall? TryFastCall(
		DecisionResult result,
		DecisionProbe probe,
		IReadOnlyDictionary<string, AiCapability> tools)
	{
		if (result.Choice(RouteKey) is not { } route || route.Option is not ("fast_action" or "fast_query")) return null;
		if (route.Confidence < FastConfidence) return null;

		if (result.Noul(SingleIntentKey) is not { } single || single < FastConfidence) return null;

		if (result.Noul(UserStateKey) is { } userState && userState >= MemoryStateBypass) return null;

		if (result.Choice(FastTargetKey) is not { } target || target.Confidence < FastConfidence) return null;

		bool expectsAction = route.Option == "fast_action";
		if (expectsAction && !ActionTargets.Contains(target.Option)) return null;
		if (!expectsAction && !QueryTargets.Contains(target.Option)) return null;

		return target.Option switch
		{
			"switch_device" => SwitchDeviceCall(result, probe, tools),
			"set_sleep_mode" => SwitchToolCall("SetSleepMode", result, tools),
			"set_automation" => SwitchToolCall("SetAutomation", result, tools),
			"resume_automation" => SimpleToolCall("ResumeAutomation", tools),
			"unquiet" => SimpleToolCall("Unquiet", tools),
			"computer_command" => ComputerCommandCall(result, route.Confidence, single, target.Confidence, tools),
			"get_house_state" => SimpleToolCall("GetHouseState", tools),
			"get_devices" => SimpleToolCall("GetDevices", tools),
			"get_sensors" => SimpleToolCall("GetSensors", tools),
			"get_automation_state" => SimpleToolCall("GetAutomationState", tools),
			"get_computer_status" => SimpleToolCall("GetComputerStatus", tools),
			"get_raspberry_status" => SimpleToolCall("GetRaspberryStatus", tools),
			_ => null
		};
	}

	private static AiToolCall? SwitchDeviceCall(
		DecisionResult result,
		DecisionProbe probe,
		IReadOnlyDictionary<string, AiCapability> tools)
	{
		if (!tools.ContainsKey("SwitchDevice")) return null;
		if (result.Choice(DeviceKey) is not { } device || device.Confidence < FastConfidence) return null;
		if (!probe.DeviceKeys.TryGetValue(device.Option, out string? deviceId)) return null;
		if (result.Choice(SwitchActionKey) is not { } action || action.Confidence < FastConfidence) return null;
		if (action.Option is not ("On" or "Off" or "Toggle")) return null;

		return new AiToolCall("SwitchDevice", new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["device"] = deviceId,
			["action"] = action.Option
		});
	}

	private static AiToolCall? SwitchToolCall(
		string toolName,
		DecisionResult result,
		IReadOnlyDictionary<string, AiCapability> tools)
	{
		if (!tools.ContainsKey(toolName)) return null;
		if (result.Choice(SwitchActionKey) is not { } action || action.Confidence < FastConfidence) return null;
		if (action.Option is not ("On" or "Off" or "Toggle")) return null;

		return new AiToolCall(toolName, new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["action"] = action.Option
		});
	}

	private static AiToolCall? ComputerCommandCall(
		DecisionResult result,
		double routeConfidence,
		double singleIntent,
		double targetConfidence,
		IReadOnlyDictionary<string, AiCapability> tools)
	{
		if (!tools.ContainsKey("CommandComputer")) return null;
		if (result.Choice(ComputerCommandKey) is not { } command) return null;
		if (command.Option is not ("Shutdown" or "Suspend" or "Reboot" or "SwapOS" or "PauseMedia" or "PlayMedia"))
			return null;

		double required = DestructiveComputerCommands.Contains(command.Option) ? DestructiveConfidence : FastConfidence;
		if (command.Confidence < required || routeConfidence < required || singleIntent < required || targetConfidence < required)
			return null;

		return new AiToolCall("CommandComputer", new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["command"] = command.Option
		});
	}

	private static AiToolCall? SimpleToolCall(string toolName, IReadOnlyDictionary<string, AiCapability> tools) =>
		tools.ContainsKey(toolName) ? new AiToolCall(toolName, new Dictionary<string, string>(StringComparer.Ordinal)) : null;

	private static IReadOnlyDictionary<string, AiCapability> PruneTools(
		DecisionResult result,
		IReadOnlyDictionary<string, AiCapability> tools,
		bool hasNotificationContext)
	{
		bool keepMemory = result.Noul(UserStateKey) is { } state && state >= ToolKeepThreshold;
		var selected = new Dictionary<string, AiCapability>(StringComparer.Ordinal);

		foreach ((string name, AiCapability capability) in tools)
		{
			string? group = GroupOf(name);
			if (group is null)
			{
				selected[name] = capability;
				continue;
			}

			if (group == GroupNotifications && hasNotificationContext)
			{
				selected[name] = capability;
				continue;
			}

			if (group == GroupMemoryVolition && keepMemory)
			{
				selected[name] = capability;
				continue;
			}

			if (result.Noul(group) is not { } probability || probability >= ToolKeepThreshold)
				selected[name] = capability;
		}

		return selected;
	}

	private static string? GroupOf(string toolName) => ToolGroups.GetValueOrDefault(toolName);

	public static string Summarize(DecisionResult? result)
	{
		if (result is null) return "unavailable";

		var parts = new List<string>();
		if (result.Choice(RouteKey) is { } route) parts.Add($"route={route.Option}({route.Confidence:0.00})");
		if (result.Noul(SingleIntentKey) is { } single) parts.Add($"single={single:0.00}");
		if (result.Noul(UserStateKey) is { } state) parts.Add($"state={state:0.00}");
		if (result.Choice(FastTargetKey) is { } target) parts.Add($"target={target.Option}({target.Confidence:0.00})");
		if (result.Choice(DeviceKey) is { } device) parts.Add($"device={device.Option}({device.Confidence:0.00})");
		if (result.Choice(SwitchActionKey) is { } action) parts.Add($"action={action.Option}({action.Confidence:0.00})");
		if (result.Choice(ComputerCommandKey) is { } command) parts.Add($"pc={command.Option}({command.Confidence:0.00})");
		return parts.Count == 0 ? "empty" : string.Join(" ", parts);
	}

	internal static string FormatInput(IReadOnlyList<ChatMessage> history, string message)
	{
		var text = new StringBuilder();
		if (history.Count > 0)
		{
			text.AppendLine("Conversation history (oldest to newest, for resolving references only):");
			foreach (ChatMessage turn in history)
			{
				string spoken = turn.Author.Length > 0 && turn.Text.StartsWith($"{turn.Author}: ", StringComparison.Ordinal)
					? turn.Text[(turn.Author.Length + 2)..]
					: turn.Text;
				text.Append(turn.Role == ChatRole.User ? "User: " : "Assistant: ").AppendLine(spoken);
			}
			text.AppendLine();
		}

		text.AppendLine("Current user message:");
		text.Append(message);
		return text.ToString();
	}

	private static string UniqueKey(string raw, int index, IReadOnlyDictionary<string, string> existing)
	{
		var clean = new StringBuilder(raw.Length);
		foreach (char ch in raw)
		{
			if (char.IsAsciiLetterOrDigit(ch)) clean.Append(char.ToLowerInvariant(ch));
			else if (ch is '_' or '-' or ' ') clean.Append('_');
		}

		string candidate = clean.ToString().Trim('_');
		if (candidate.Length == 0 || candidate == "none") candidate = $"device_{index}";
		if (!existing.ContainsKey(candidate)) return candidate;

		return $"{candidate}_{index}";
	}
}
