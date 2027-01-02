using CortanaKernel.Application;
using CortanaKernel.Domain.Ai;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Domain.Scheduling;
using CortanaKernel.Domain.Settings;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.History;
using CortanaKernel.Domain.Notes;
using CortanaKernel.Domain.Volition;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace CortanaKernel.Infrastructure.Persistence;

internal static class KernelFiles
{
	public static string Path(string name) => CortanaEnvironment.Path_(CortanaFolder.Config, $"CortanaKernel/{name}");
}

public sealed class JsonModuleSettingsRepository : IModuleSettingsRepository
{
	private static readonly string File = KernelFiles.Path("Modules.json");

	public Dictionary<string, bool> Load() => JsonStore.Read<Dictionary<string, bool>>(File) ?? [];

	public bool Save(Dictionary<string, bool> enabled) => JsonStore.Write(File, enabled);
}

public sealed class JsonNotificationRepository : INotificationRepository
{
	private static readonly string File = KernelFiles.Path("Notifications.json");
	public IReadOnlyList<NotificationEntry> Load() => JsonStore.Read<List<NotificationEntry>>(File) ?? [];
	public bool Save(IReadOnlyList<NotificationEntry> entries) => JsonStore.Write(File, entries);
}

public sealed class JsonNotificationRoutingRepository : INotificationRoutingRepository
{
	private static readonly string File = KernelFiles.Path("NotificationRouting.json");
	public IReadOnlyList<ChannelRouteRule>? Load() => JsonStore.Read<List<ChannelRouteRule>>(File);
	public bool Save(IReadOnlyList<ChannelRouteRule> rules) => JsonStore.Write(File, rules);
}

public sealed class JsonSettingsRepository : ISettingsRepository
{
	private static readonly string File = KernelFiles.Path("Settings.json");

	public IReadOnlyDictionary<SettingKey, string> Load()
	{
		Dictionary<string, string> stored = JsonStore.Read<Dictionary<string, string>>(File) ?? [];
		var values = new Dictionary<SettingKey, string>();

		foreach ((string name, string value) in stored)
			if (Enum.TryParse(name, true, out SettingKey key)) values[key] = value;
			else Log.Write("Settings", $"Ignoring '{name}', it is no longer a setting");

		return values;
	}

	public bool Save(IReadOnlyDictionary<SettingKey, string> values) =>
		JsonStore.Write(File, values.ToDictionary(entry => entry.Key.ToString(), entry => entry.Value));
}

public sealed class JsonAiSettingsRepository : IAiSettingsRepository
{
	private static readonly string File = KernelFiles.Path("Ai.json");

	private sealed record Stored(Dictionary<string, double> Values, string Model)
	{
		public Stored() : this([], nameof(LlmFamily.Helium)) { }
	}

	/// Keys are read one by one: a setting that no longer exists is skipped, never taking the file with it
	public IReadOnlyDictionary<AiSettingKey, double> Load()
	{
		var values = new Dictionary<AiSettingKey, double>();

		foreach ((string name, double value) in JsonStore.ReadOrNew<Stored>(File).Values)
			if (Enum.TryParse(name, out AiSettingKey key)) values[key] = value;
			else Log.Write("Settings", $"Ignoring '{name}', which is no longer an AI setting");

		return values;
	}

	public string LoadModel() => JsonStore.ReadOrNew<Stored>(File).Model;

	public bool Save(IReadOnlyDictionary<AiSettingKey, double> values, string model) =>
		JsonStore.Write(File, new Stored(values.ToDictionary(entry => entry.Key.ToString(), entry => entry.Value), model));
}

public sealed class JsonScheduleRepository : IScheduleRepository
{
	private static readonly string File = KernelFiles.Path("Schedules.json");

	public IReadOnlyList<Schedule> Load() => JsonStore.Read<List<Schedule>>(File) ?? [];

	public bool Save(IReadOnlyList<Schedule> schedules) => JsonStore.Write(File, schedules);
}

/// One file per conversation, so `chat` survives a Kernel restart and conversations stay independent
public sealed class JsonConversationRepository : IConversationRepository
{
	private static readonly string Folder = KernelFiles.Path("Conversations");
	private static readonly TimeSpan IdleExpiry = TimeSpan.FromDays(30);

	public JsonConversationRepository()
	{
		Directory.CreateDirectory(Folder);
		Prune();
	}

	public Conversation? Load(string id) => JsonStore.Read<Conversation>(PathFor(id));

	public bool Save(Conversation conversation) => JsonStore.Write(PathFor(conversation.Id), conversation);

	public bool Delete(string id)
	{
		try
		{
			System.IO.File.Delete(PathFor(id));
			return true;
		}
		catch (Exception ex)
		{
			Log.Error("Conversations", $"Could not delete '{id}': {ex.Message}");
			return false;
		}
	}

	public IReadOnlyList<string> Ids()
	{
		try
		{
			return [.. Directory.EnumerateFiles(Folder, "*.json").Select(System.IO.Path.GetFileNameWithoutExtension).OfType<string>()];
		}
		catch (Exception)
		{
			return [];
		}
	}

	private void Prune()
	{
		try
		{
			DateTime cutoff = DateTime.UtcNow - IdleExpiry;
			foreach (string file in Directory.EnumerateFiles(Folder, "*.json"))
				if (System.IO.File.GetLastWriteTimeUtc(file) < cutoff) System.IO.File.Delete(file);
		}
		catch (Exception ex)
		{
			Log.Error("Conversations", $"Could not prune: {ex.Message}");
		}
	}

	/// Conversation ids come from clients ("web:...", "discord:123"), sanitised into filenames
	private static string PathFor(string id) =>
		System.IO.Path.Combine(Folder, string.Concat(id.Select(character =>
			char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_')) + ".json");
}

public sealed class JsonMemoryRepository : IMemoryRepository
{
	private static readonly string Store = KernelFiles.Path("Memory.json");

	public IReadOnlyList<MemoryEntry> Load() => JsonStore.Read<List<MemoryEntry>>(Store) ?? [];

	public bool Save(IReadOnlyList<MemoryEntry> memories) => JsonStore.Write(Store, memories);
}

/// One JSON array of days. A year is a few hundred small rows, so it is read whole
public sealed class JsonRhythmRepository : IRhythmRepository
{
	private static readonly string Store = KernelFiles.Path("Days.json");
	private const int Keep = 400;

	private readonly Lock _gate = new();

	public IReadOnlyList<DaySummary> Load(int days)
	{
		lock (_gate)
		{
			List<DaySummary> all = JsonStore.Read<List<DaySummary>>(Store) ?? [];
			return [.. all.OrderByDescending(day => day.Day).Take(Math.Max(1, days))];
		}
	}

	public bool Save(DaySummary day)
	{
		lock (_gate)
		{
			List<DaySummary> all = JsonStore.Read<List<DaySummary>>(Store) ?? [];

			all.RemoveAll(entry => entry.Day == day.Day);
			all.Add(day);

			return JsonStore.Write(Store, all.OrderByDescending(entry => entry.Day).Take(Keep).OrderBy(entry => entry.Day).ToList());
		}
	}
}

public sealed class JsonNoteRepository : INoteRepository
{
	private static readonly string Store = KernelFiles.Path("Notes.json");

	public IReadOnlyList<Note> Load() => JsonStore.Read<List<Note>>(Store) ?? [];

	public bool Save(IReadOnlyList<Note> notes) => JsonStore.Write(Store, notes);
}

public sealed class JsonVolitionRepository : IVolitionRepository
{
	private static readonly string Store = KernelFiles.Path("Volition.json");

	public VolitionState Load() => JsonStore.Read<VolitionState>(Store) ?? new VolitionState();

	public bool Save(VolitionState state) => JsonStore.Write(Store, state);
}

public sealed class JsonFabricRepository : IFabricRepository
{
	private static readonly string Sources = KernelFiles.Path("Sources.json");
	private static readonly string Registered = KernelFiles.Path("Registrations.json");
	private static readonly string Channels = KernelFiles.Path("DeviceChannels.json");

	public IReadOnlyList<SourceDescriptor> LoadSources() => JsonStore.Read<List<SourceDescriptor>>(Sources) ?? [];

	public void SaveSources(IReadOnlyList<SourceDescriptor> sources) => JsonStore.Write(Sources, sources);

	/// A file written before composites existed has no `composites` key at all, and a positional record
	/// leaves that null rather than empty, so every list is normalised on the way in
	public Result<Registrations?> LoadRegistrations()
	{
		Result<JsonObject?> stored = JsonStore.ReadResult<JsonObject>(Registered);
		try
		{
			if (stored.IsOk)
			{
				if (stored.Value is not { } saved) return Result.Ok<Registrations?>(null);
				Registrations registrations = DecodeRegistrations(saved);
				int version = saved["deviceVersion"]?.GetValue<int>() ?? 0;
				// Preserve saved sensor IDs when moving the old Kernel-owned channel to the desktop agent.
				VirtualSensor[] sensors =
				[
					.. registrations.Sensors.Select(sensor =>
						string.Equals(sensor.Source, SourceIds.Kernel, StringComparison.OrdinalIgnoreCase)
						&& string.Equals(sensor.Channel, SensorIds.DesktopConnected, StringComparison.OrdinalIgnoreCase)
							? sensor with { Source = SourceIds.Computer } : sensor)
				];
				bool movedSensor = !sensors.SequenceEqual(registrations.Sensors);
				if (movedSensor) registrations = registrations with { Sensors = sensors };
				if (version == Registrations.CurrentDeviceVersion)
					return !movedSensor || SaveRegistrations(registrations)
						? Result.Ok<Registrations?>(registrations)
						: Result.Fail<Registrations?>("Could not migrate the desktop sensor registration");
				if (version != 0) return Result.Fail<Registrations?>("Unsupported device registration version");

				string archive = Registered + ".before-device-reset";
				if (!File.Exists(archive) && !JsonStore.Write(archive, saved))
					return Result.Fail<Registrations?>("Could not archive the previous device registrations");
				if (!RetireDeviceBinds(registrations.Devices))
					return Result.Fail<Registrations?>("Could not retire binds for the removed devices");
				registrations = registrations with { Devices = [] };
				return SaveRegistrations(registrations)
					? Result.Ok<Registrations?>(registrations)
					: Result.Fail<Registrations?>("Could not save the empty device registrations");
			}
			Log.Error("Storage", stored.Error);
		}
		catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
		{
			Log.Error("Storage", $"Could not read registrations: {ex.Message}");
		}

		return Result.Fail<Registrations?>("Registrations are unreadable. Repair Registrations.json and restart the Kernel");
	}

	private static bool RetireDeviceBinds(IReadOnlyList<VirtualDevice> devices)
	{
		if (devices.Count == 0) return true;
		string file = KernelFiles.Path("Binds.json");
		Result<List<Bind>?> stored = JsonStore.ReadResult<List<Bind>>(file);
		if (!stored.IsOk) return false;
		if (stored.Value is not { } binds) return true;

		var removed = devices.Select(device => device.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
		List<Bind> remaining = [.. binds.Where(bind => !removed.Contains(bind.Device))];
		if (remaining.Count == binds.Count) return true;

		string archive = file + ".before-device-reset";
		return (File.Exists(archive) || JsonStore.Write(archive, binds)) && JsonStore.Write(file, remaining);
	}


	/// Decode saved sensor reporting and holding choices, including the older boolean format.
	internal static Registrations DecodeRegistrations(JsonObject? stored)
	{
		Registrations? parsed = stored?.Deserialize<Registrations>(CortanaEnvironment.FileJson);
		if (parsed is null) return new Registrations([], [], []);

		var result = new Registrations(parsed.Devices ?? [], parsed.Sensors ?? [], parsed.Composites ?? []);
		if (result.Composites.Any(composite => composite.Id.Equals(SensorIds.Presence, StringComparison.OrdinalIgnoreCase)))
			return result;

		JsonArray? sensors = stored?["sensors"] as JsonArray;
		if (sensors is null || !sensors.OfType<JsonObject>().Any(sensor => sensor.ContainsKey("presence") || sensor.ContainsKey("feedsPresence")))
			return result;

		VirtualSensor? legacy = result.Sensors.FirstOrDefault(sensor =>
			sensor.Id.Equals(SensorIds.Presence, StringComparison.OrdinalIgnoreCase)
			&& sensor.Source.Equals(SourceIds.Kernel, StringComparison.OrdinalIgnoreCase)
			&& sensor.Channel.Equals(SensorIds.Presence, StringComparison.OrdinalIgnoreCase));
		if (legacy is null && result.Sensors.Any(sensor => sensor.Id.Equals(SensorIds.Presence, StringComparison.OrdinalIgnoreCase)))
			return result;

		var inputs = new List<CompositeInput>();
		foreach (JsonObject sensor in sensors.OfType<JsonObject>())
		{
			string role = sensor["presence"]?.ToString() ??
				(sensor["feedsPresence"]?.GetValue<bool>() == true ? "Reports" : "None");
			bool reports = role.Equals("Reports", StringComparison.OrdinalIgnoreCase) || role == "2";
			bool sustains = role.Equals("Sustains", StringComparison.OrdinalIgnoreCase) || role == "1";
			string? id = sensor["id"]?.GetValue<string>();
			if ((!reports && !sustains) || string.IsNullOrWhiteSpace(id)
				|| id.Equals(SensorIds.Presence, StringComparison.OrdinalIgnoreCase)) continue;
			inputs.Add(new CompositeInput(id, Starts: reports));
		}

		var presence = new Composite(SensorIds.Presence, legacy?.Name ?? "Presence", inputs,
			IconHigh: legacy?.IconHigh ?? "🚶", IconLow: legacy?.IconLow ?? "🫥", InStatus: legacy?.InStatus ?? false);
		return result with { Composites = [.. result.Composites, presence] };
	}

	public bool SaveRegistrations(Registrations registrations) => JsonStore.Write(Registered, registrations);

	public Result<IReadOnlyDictionary<string, PowerState>> LoadChannels()
	{
		Result<Dictionary<string, PowerState>?> stored = JsonStore.ReadResult<Dictionary<string, PowerState>>(Channels);
		if (stored.IsOk) return Result.Ok<IReadOnlyDictionary<string, PowerState>>(stored.Value ?? []);

		Log.Error("Storage", stored.Error);
		return Result.Fail<IReadOnlyDictionary<string, PowerState>>("Output state is unreadable. Repair DeviceChannels.json and restart the Kernel");
	}

	public bool SaveChannels(IReadOnlyDictionary<string, PowerState> channels) =>
		JsonStore.Write(Channels, channels);
}

public sealed class JsonBindRepository : IBindRepository
{
	private static readonly string Store = KernelFiles.Path("Binds.json");

	public IReadOnlyList<Bind> Load() => JsonStore.Read<List<Bind>>(Store) ?? FabricDefaults.Binds;

	public bool Save(IReadOnlyList<Bind> binds) => JsonStore.Write(Store, binds);
}

public sealed class JsonWarningRepository : IWarningRepository
{
	private static readonly string Store = KernelFiles.Path("Warnings.json");

	public IReadOnlyList<Warning> Load() => JsonStore.Read<List<Warning>>(Store) ?? [];

	public bool Save(IReadOnlyList<Warning> warnings) => JsonStore.Write(Store, warnings);
}

public sealed class JsonLayoutRepository
{
	private readonly string _path;
	private readonly string _pcCommandsPath;
	private readonly Lock _pcCommandsGate = new();

	public JsonLayoutRepository() : this(KernelFiles.Path("Layout.json")) { }

	internal JsonLayoutRepository(string path)
	{
		_path = path;
		_pcCommandsPath = Path.ChangeExtension(path, ".pc-commands.json");
	}

	public Result<DashboardLayout?> Load()
	{
		Result<DashboardLayout?> result = JsonStore.ReadResult<DashboardLayout>(_path);
		return result.IsOk && result.Value is { } layout && (layout.Devices is null || layout.Sensors is null)
			? Result.Fail<DashboardLayout?>("Layout is missing devices or sensors")
			: result;
	}

	public bool Save(DashboardLayout layout) => Load().IsOk && JsonStore.Write(_path, layout);

	public Result<CommandLayout?> LoadCommands() => JsonStore.ReadResult<CommandLayout>(_pcCommandsPath);

	public bool SaveCommands(CommandLayout changes)
	{
		lock (_pcCommandsGate)
		{
			Result<CommandLayout?> stored = LoadCommands();
			if (!stored.IsOk) return false;

			var layout = new CommandLayout(
				changes.Dashboard ?? stored.Value?.Dashboard,
				changes.Hidden ?? stored.Value?.Hidden,
				changes.RaspberryHidden ?? stored.Value?.RaspberryHidden);
			return JsonStore.Write(_pcCommandsPath, layout);
		}
	}
}
