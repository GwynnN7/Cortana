using CortanaKernel.Domain.Settings;
using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Ai;
using CortanaKernel.Domain.History;
using CortanaKernel.Domain.Fabric;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

public sealed class HistoryService(
	IHistoryRepository repository,
	IRhythmRepository rhythm,
	Fabric sensors,
	Lazy<DeviceService> devices,
	ActivityRegistry activity,
	AiSettingsStore aiSettings,
	SettingsStore flags,
	TimeProvider clock,
	KernelModules modules)
{
	private const int MaxSamples = 240;

	public IReadOnlyList<string> Metrics => repository.Metrics;

	public HistoryInfoResponse Info() => new(
		repository.Metrics,
		aiSettings.Integer(AiSettingKey.HistoryRetentionDays),
		aiSettings.Integer(AiSettingKey.HistorySampleMinutes),
		repository.DiskUsage());

	public Result<HistorySeries> Series(string metric, int hours, DateTimeOffset? until = null)
	{
		string wanted = metric.Trim().ToLowerInvariant();
		if (!repository.Metrics.Contains(wanted))
			return Result.Fail<HistorySeries>($"Unknown metric '{metric}'. Valid metrics: {string.Join(", ", repository.Metrics)}");

		DateTimeOffset to = until ?? DateTimeOffset.Now;
		if (to > DateTimeOffset.Now) to = DateTimeOffset.Now;
		DateTimeOffset from = to.AddHours(-Math.Clamp(hours, 1, 24 * 365));

		IReadOnlyList<HistoryPoint> points = repository.Read(wanted, from, to);

		if (points.Count == 0)
			return Result.Ok(new HistorySeries(wanted, Unit(wanted), 0, 0, 0, 0, from, to, []));

		var (samples, segmentStarts) = ChartSamples(points);
		return Result.Ok(new HistorySeries(
			wanted,
			Unit(wanted),
			points.Count,
			Math.Round(points.Min(point => point.Value), 1),
			Math.Round(points.Max(point => point.Value), 1),
			Math.Round(points.Average(point => point.Value), 1),
			from,
			to,
			samples,
			segmentStarts));
	}

	public Result<AnalysisResult> Analyse(AnalysisRequest request)
	{
		string metric = request.Metric.Trim().ToLowerInvariant();
		if (!repository.Metrics.Contains(metric))
			return Result.Fail<AnalysisResult>($"Unknown metric '{request.Metric}'. Valid metrics: {string.Join(", ", repository.Metrics)}");

		IReadOnlyList<HistoryPoint> points = repository.Read(metric, request.From, request.To);
		IReadOnlyList<HistoryPoint> comparison = request is { CompareFrom: { } from, CompareTo: { } to }
			? repository.Read(metric, from, to)
			: [];

		return Result.Ok(HistoryAnalysis.Run(
			request.Function, metric, Unit(metric), points, comparison, request.At, request.State, request.WindowMinutes));
	}

	internal async Task Run(CancellationToken stoppingToken)
	{
		repository.Prune(aiSettings.Integer(AiSettingKey.HistoryRetentionDays));

		DateOnly? previewed = null;
		DateOnly? closed = null;
		while (!stoppingToken.IsCancellationRequested)
		{
			TimeSpan every = TimeSpan.FromMinutes(Math.Clamp(aiSettings.Integer(AiSettingKey.HistorySampleMinutes), 1, 60));

			try
			{
				await Task.Delay(every, stoppingToken);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			if (!flags.Flag(SettingKey.HistoryEnabled)) continue;

			try
			{
				using KernelModules.Lease? fabric = modules.TryAcquire(ModuleIds.Fabric);
				if (fabric is not null) repository.Append(Sample());

				DateTimeOffset now = clock.GetLocalNow();
				DateOnly today = DateOnly.FromDateTime(now.Date);
				if (now.Hour >= aiSettings.Integer(AiSettingKey.WrapupHour) && previewed != today)
				{
					if (repository.ReadDay(today).Count > 0 && Summarise(today).IsOk) previewed = today;
				}

				DateOnly yesterday = today.AddDays(-1);
				if (closed != yesterday)
				{
					if (repository.ReadDay(yesterday).Count > 0)
					{
						Result<DaySummary> summary = Summarise(yesterday);
						if (!summary.IsOk) Log.Error("History", summary.Error);
					}
					repository.Prune(aiSettings.Integer(AiSettingKey.HistoryRetentionDays));
					closed = yesterday;
				}
			}
			catch (Exception ex)
			{
				Log.Error("History", $"Could not record a sample: {ex.Message}");
			}
		}
	}

	/// Everything worth saying about a stretch of the day, in plain lines an LLM can read.
	public IReadOnlyList<string> Digest(DateTimeOffset from, DateTimeOffset to)
	{
		IReadOnlyList<HistorySample> rows = Rows(from, to);
		ObservedInterval[] intervals = [.. ObservedHistory.Intervals(rows, from, to)];
		var lines = new List<string>();

		foreach (VirtualSensor sensor in sensors.Registered)
		{
			if (sensor.Kind == ReadingKind.Boolean)
			{
				double minutes = ObservedHistory.Minutes(intervals, sensor.Id, value => value >= 0.5);
				if (minutes > 0) lines.Add($"{sensor.Name.ToLowerInvariant()} for {Spell(minutes)}");
				continue;
			}

			double[] values = Values(rows.Where(row => row.At >= from && row.At < to), sensor.Id);
			if (values.Length < 2) continue;
			string unit = sensor.Unit;
			lines.Add($"{sensor.Name.ToLowerInvariant()} from {Units.Number(values.Min())}{unit} " +
				$"to {Units.Number(values.Max())}{unit}, averaging {Units.Number(values.Average())}{unit}");
		}

		foreach (VirtualDevice device in sensors.RegisteredDevices)
		{
			double minutes = ObservedHistory.Minutes(intervals, device.Id, value => value >= 0.5);
			if (minutes > 0) lines.Add($"{device.Name.ToLowerInvariant()} on for {Spell(minutes)}");
		}

		foreach (ActivityCategory category in Enum.GetValues<ActivityCategory>())
		{
			double minutes = ObservedHistory.Minutes(intervals, "activity", value => Math.Abs(value - (int)category) < 0.5);
			if (minutes > 0) lines.Add($"{category.ToString().ToLowerInvariant()} for {Spell(minutes)}");
		}

		double music = ObservedHistory.Minutes(intervals, "music", value => value >= 0.5);
		if (music > 0) lines.Add($"music playing for {Spell(music)}");

		if (rows.Count == 0) return lines;
		HistoryCoverage coverage = ObservedHistory.Coverage(rows, intervals, from, to);
		lines.Add($"Recorded coverage: {coverage.ObservedMinutes:0.#} of {coverage.WindowMinutes:0.#} minutes; {coverage.UncertainTimestamps} uncertain timestamps");
		return lines;
	}

	public Result<DaySummary> Summarise(DateOnly day) => Summarise(day, repository.ReadDay(day));

	private Result<DaySummary> Summarise(DateOnly day, IReadOnlyList<HistorySample> rows)
	{
		TimeZoneInfo zone = clock.LocalTimeZone;
		var (from, to) = ObservedHistory.Day(day, zone);
		ObservedInterval[] intervals = [.. ObservedHistory.Intervals(rows, from, to)];

		double Minutes(string metric) => ObservedHistory.Minutes(intervals, metric, value => value >= 0.5);
		int? Transition(string metric, bool rising) => ObservedHistory.Transition(intervals, metric, zone, rising);

		var byActivity = new Dictionary<string, double>();
		foreach (ActivityCategory category in Enum.GetValues<ActivityCategory>())
		{
			double minutes = ObservedHistory.Minutes(intervals, "activity", value => Math.Abs(value - (int)category) < 0.5);
			if (minutes > 0) byActivity[category.ToString()] = minutes;
		}

		var byDevice = new Dictionary<string, double>();
		foreach (VirtualDevice device in sensors.RegisteredDevices)
		{
			double minutes = Minutes(device.Id);
			if (minutes > 0) byDevice[device.Id] = minutes;
		}

		var averages = new Dictionary<string, double>();
		foreach (VirtualSensor sensor in sensors.Registered.Where(entry => entry.Kind == ReadingKind.Number))
		{
			double[] values = Values(rows, sensor.Id);
			if (values.Length > 1) averages[sensor.Id] = Math.Round(values.Average(), 1);
		}

		var summary = new DaySummary(day, day.DayOfWeek,
			Transition(SensorIds.Presence, true), Transition(SensorIds.Presence, false),
			Transition(DeviceIds.Computer, true), Transition(DeviceIds.Computer, false),
			Transition(SensorIds.Sleep, true),
			Minutes(SensorIds.Presence), Minutes(DeviceIds.Computer), Minutes("music"),
			byActivity, byDevice, averages, ObservedHistory.Coverage(rows, intervals, from, to));

		return rhythm.Save(summary) ? Result.Ok(summary) : Result.Fail<DaySummary>($"Could not save history summary for {day}");
	}

	public IReadOnlyList<DaySummary> Days(int days = 30) => rhythm.Load(days);

	public Result<string> Backfill(int days)
	{
		DateOnly today = DateOnly.FromDateTime(clock.GetLocalNow().Date);
		var written = 0;

		for (var back = 1; back <= Math.Clamp(days, 1, 400); back++)
		{
			DateOnly day = today.AddDays(-back);
			IReadOnlyList<HistorySample> rows = repository.ReadDay(day);
			if (rows.Count < 2) continue;

			Result<DaySummary> summary = Summarise(day, rows);
			if (!summary.IsOk) return Result.Fail<string>($"{summary.Error}. {written} day(s) saved");
			written++;
		}

		return Result.Ok($"{written} day(s) summarised from what is on disk");
	}

	public Result<DesktopSessions> Sessions(int days, string roomMetric)
	{
		if (Resolve(roomMetric) is not { } metric) return Result.Fail<DesktopSessions>(Unknown(roomMetric));
		DateTimeOffset to = clock.GetUtcNow();
		DateTimeOffset from = to.AddDays(-Math.Clamp(days, 1, 30));
		return Result.Ok(ObservedHistory.Desktop(Rows(from, to), from, to, clock.LocalTimeZone, metric, Unit(metric)));
	}

	private IReadOnlyList<HistorySample> Rows(DateTimeOffset from, DateTimeOffset to)
	{
		TimeZoneInfo zone = clock.LocalTimeZone;
		var rows = new List<HistorySample>();
		DateOnly first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).Date);
		DateOnly last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).Date);
		for (DateOnly day = first; day <= last; day = day.AddDays(1)) rows.AddRange(repository.ReadDay(day));
		return rows;
	}

	private static double[] Values(IEnumerable<HistorySample> rows, string metric) =>
		[.. rows.Select(row => row.Values.GetValueOrDefault(metric)).OfType<double>()];

	/// How today compares with the usual for this weekday, which is what makes a remark worth making
	public RhythmView Rhythm(string metric, int weeks = 8)
	{
		IReadOnlyList<DaySummary> all = rhythm.Load(weeks * 7);
		DateOnly today = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);

		Func<DaySummary, int?> pick = metric.ToLowerInvariant() switch
		{
			"up" or "firstpresence" => day => day.FirstPresence,
			"bed" or "lastpresence" => day => day.LastPresence,
			"computeron" => day => day.ComputerOn,
			"computeroff" => day => day.ComputerOff,
			_ => day => day.SleepAt
		};

		DaySummary[] sameWeekday = [.. all.Where(day => day.Weekday == today.DayOfWeek && day.Day != today)];
		int? usual = DayRhythm.Usual(sameWeekday.Select(pick));
		int? now = all.FirstOrDefault(day => day.Day == today) is { } current ? pick(current) : null;

		string summary = usual is null
			? $"There is no usual {metric} for a {today.DayOfWeek} yet, only {sameWeekday.Length} of them recorded"
			: now is null
				? $"Usually {DayRhythm.Spell(usual)} on a {today.DayOfWeek}, from {sameWeekday.Length} of them. Nothing today yet"
				: Compare(metric, usual.Value, now.Value, today.DayOfWeek, sameWeekday.Length);

		return new RhythmView(metric, usual, now, sameWeekday.Length, summary);
	}

	private static string Compare(string metric, int usual, int now, DayOfWeek weekday, int days)
	{
		int drift = now - usual;
		string usually = $"usually {DayRhythm.Spell(usual)} on a {weekday}, from {days} of them";

		return Math.Abs(drift) switch
		{
			< 20 => $"{metric} at {DayRhythm.Spell(now)}, about normal — {usually}",
			< 60 => $"{metric} at {DayRhythm.Spell(now)}, {Math.Abs(drift)} minutes {(drift > 0 ? "later" : "earlier")} than usual — {usually}",
			_ => $"{metric} at {DayRhythm.Spell(now)}, {Math.Abs(drift) / 60.0:0.#} hours {(drift > 0 ? "later" : "earlier")} than usual — {usually}"
		};
	}

	private static string Spell(double minutes) =>
		minutes >= 90 ? $"{minutes / 60:0.#} hours" : $"{minutes:0} minutes";

	public Result<BaselineResult> CompareToUsual(string metric, int days = 21, DateTimeOffset? at = null)
	{
		string wanted = metric.Trim().ToLowerInvariant();
		if (!repository.Metrics.Contains(wanted))
			return Result.Fail<BaselineResult>($"Unknown metric '{metric}'. Valid metrics: {string.Join(", ", repository.Metrics)}");

		DateTimeOffset moment = at ?? DateTimeOffset.Now;
		int window = Math.Clamp(days, 1, 365);

		IReadOnlyList<HistoryPoint> points = repository.Read(wanted, moment.AddDays(-window), moment);
		double? current = points.Count > 0 ? points[^1].Value : null;

		return Result.Ok(HistoryBaseline.Build(wanted, Unit(wanted), points, current, moment.Hour));
	}

	public Result<CorrelationResult> Correlate(string metric, string against, int hours = 24)
	{
		if (Resolve(metric) is not { } left) return Result.Fail<CorrelationResult>(Unknown(metric));
		if (Resolve(against) is not { } right) return Result.Fail<CorrelationResult>(Unknown(against));

		DateTimeOffset now = DateTimeOffset.Now;
		DateTimeOffset from = now.AddHours(-Math.Clamp(hours, 1, 720));

		return Result.Ok(HistoryCorrelation.Correlate(left, right,
			repository.Read(left, from, now), repository.Read(right, from, now)));
	}

	public Result<CorrelationResult> DuringActivity(string metric, ActivityCategory category, int hours = 72)
	{
		if (Resolve(metric) is not { } wanted) return Result.Fail<CorrelationResult>(Unknown(metric));

		DateTimeOffset now = DateTimeOffset.Now;
		DateTimeOffset from = now.AddHours(-Math.Clamp(hours, 1, 720));

		return Result.Ok(HistoryCorrelation.Split(wanted, Unit(wanted), "activity", (int)category,
			repository.Read(wanted, from, now), repository.Read("activity", from, now),
			category.ToString().ToLowerInvariant()));
	}

	/// How a room metric has moved since the current stretch of desktop activity began
	public Result<SessionInsight> ThisSession(string metric, int hours = 12)
	{
		if (Resolve(metric) is not { } wanted) return Result.Fail<SessionInsight>(Unknown(metric));

		DateTimeOffset now = DateTimeOffset.Now;
		DateTimeOffset from = now.AddHours(-Math.Clamp(hours, 1, 720));

		IReadOnlyList<HistoryPoint> activity = repository.Read("activity", from, now);
		if (activity.Count == 0) return Result.Fail<SessionInsight>("Nothing has been recorded about the desktop yet");

		var category = (ActivityCategory)(int)activity[^1].Value;
		DateTimeOffset since = activity[^1].At;

		for (int i = activity.Count - 1; i >= 0; i--)
		{
			if ((int)activity[i].Value != (int)category) break;
			since = activity[i].At;
		}

		return Result.Ok(HistoryCorrelation.Session(wanted, Unit(wanted), category, since, repository.Read(wanted, from, now)));
	}

	/// A metric is a sensor, a device or one of the desktop facts, and only sensors carry a unit
	private string Unit(string metric) => sensors.Sensor(metric)?.Unit ?? "";

	private string? Resolve(string metric)
	{
		string wanted = metric.Trim().ToLowerInvariant();
		return repository.Metrics.Contains(wanted) ? wanted : null;
	}

	private string Unknown(string metric) =>
		$"Unknown metric '{metric}'. Valid metrics: {string.Join(", ", repository.Metrics)}";

	private HistorySample Sample()
	{
		var values = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);

		foreach (VirtualSensor sensor in sensors.Registered)
			values[sensor.Id] = sensors.Read(sensor.Id)?.Value;

		foreach (DeviceView device in devices.Value.All())
			values[device.Device] = device.Uncertain ? null : device.State == PowerState.On ? 1 : 0;

		// Keep the historical desktop session series backed by the agent, independent of devices.
		values[DeviceIds.Computer] = sensors.Read(FabricDefaults.DesktopConnected)?.Value;
		DesktopActivity? current = activity.Current;
		values["activity"] = current is { Locked: true } or { IdleSeconds: >= 0 } ? (int)current.Category : null;
		values["music"] = activity.Current?.Playing is { } playing ? playing.Paused ? 0 : 1 : null;

		return new HistorySample(DateTimeOffset.Now, values);
	}

	private static double Percent(double used, double total) => total > 0 ? Math.Round(used / total * 100, 1) : 0;

	private (IReadOnlyList<HistoryPoint> Samples, IReadOnlyList<int> SegmentStarts) ChartSamples(IReadOnlyList<HistoryPoint> points)
	{
		int count = Math.Min(points.Count, MaxSamples);
		double step = (points.Count - 1d) / Math.Max(1, count - 1);
		var samples = new List<HistoryPoint>(count) { points[0] };
		var segmentStarts = new List<int>();
		TimeSpan gapLimit = TimeSpan.FromMinutes(Math.Clamp(3 * aiSettings.Integer(AiSettingKey.HistorySampleMinutes), 2, 65));

		// Check the original intervals so downsampling neither creates nor hides a gap.
		var previous = 0;
		for (var sample = 1; sample < count; sample++)
		{
			int index = (int)Math.Round(sample * step);
			for (int raw = previous + 1; raw <= index; raw++)
			{
				if (points[raw].At - points[raw - 1].At <= gapLimit) continue;
				segmentStarts.Add(sample);
				break;
			}

			samples.Add(points[index]);
			previous = index;
		}

		return (samples, segmentStarts);
	}
}
