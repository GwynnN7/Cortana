using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CortanaLib.Contracts;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Ai;

public readonly record struct ModelCandidate(LlmFamily Family, string Model);

/// Provider-specific model ids, ranked per family, refreshed daily and removed when rate limited
public sealed partial class ModelCatalogue
{
	private sealed record Limit(TimeSpan Wait, string Reason);

	private static readonly TimeSpan BriefCooldown = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(20);
	private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
	private static readonly string[] Excluded = ["tts", "image", "embedding", "omni", "vision", "live", "native-audio", "latest", "decision", "transcribe"];

	private static readonly IReadOnlyDictionary<LlmFamily, string[]> Fallback = new Dictionary<LlmFamily, string[]>
	{
		[LlmFamily.Helium] = ["gemini-4-helium"],
		[LlmFamily.Hydrogen] = ["gemini-4-hydrogen"],
		[LlmFamily.Flash] = ["gemini-3.8-flash", "gemini-3.7-flash", "gemini-3.6-flash", "gemini-3.5-flash", "gemini-3-flash-preview"],
		[LlmFamily.FlashLite] = ["gemini-3.5-flash-lite", "gemini-3.1-flash-lite", "gemini-2.5-flash-lite"],
		[LlmFamily.Gemma] = ["gemma-4-31b-it", "gemma-4-26b-a4b-it"]
	};

	private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new();
	private readonly Lock _gate = new();
	private Dictionary<LlmFamily, string[]> _chains = Fallback.ToDictionary(entry => entry.Key, entry => entry.Value);

	[GeneratedRegex(@"(\d+(?:\.\d+)?)")] private static partial Regex Version { get; }
	[GeneratedRegex(@"(\d+)b")] private static partial Regex Size { get; }

	private string[] Chain(LlmFamily family)
	{
		lock (_gate) return _chains.TryGetValue(family, out string[]? chain) && chain.Length > 0 ? chain : Fallback[family];
	}

	public string Current(LlmFamily family)
	{
		string[] chain = Chain(family);
		return chain.FirstOrDefault(Available) ?? chain.MinBy(model => _cooldowns.GetValueOrDefault(model, DateTime.MinValue)) ?? chain[0];
	}

	public bool Available(string model) => !_cooldowns.TryGetValue(model, out DateTime until) || until <= DateTime.UtcNow;

	public bool FamilyAvailable(LlmFamily family) => Chain(family).Any(Available);

	public string[] Candidates(IEnumerable<LlmFamily> families) => [.. families.SelectMany(Chain)];

	public ModelCandidate[] Ranked(IEnumerable<LlmFamily> families) =>
		[.. families.SelectMany(family => Chain(family).Select(model => new ModelCandidate(family, model)))];

	public void Penalise(string model, string payload, TimeSpan? retryAfter = null)
	{
		Limit limit = ReadLimit(payload);
		TimeSpan wait = retryAfter > limit.Wait ? retryAfter.Value : limit.Wait;
		DateTime until = DateTime.UtcNow + wait;
		_cooldowns.AddOrUpdate(model, until, (_, previous) => previous > until ? previous : until);
		Log.Write("Ai", $"{model} temporarily unavailable ({limit.Reason}), parked for {Describe(wait)}");
	}

	internal async Task RunAsync(CancellationToken stoppingToken)
	{
		await Refresh(stoppingToken);

		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				await Task.Delay(UntilTomorrow(), stoppingToken);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			await Refresh(stoppingToken);
		}
	}

	private async Task Refresh(CancellationToken token)
	{
		string? key = CortanaEnvironment.Read("CORTANA_GEMINI_KEY");
		if (string.IsNullOrWhiteSpace(key)) return;

		try
		{
			using var client = new HttpClient { Timeout = RefreshTimeout };
			string payload = await client.GetStringAsync($"https://generativelanguage.googleapis.com/v1beta/models?key={key}", token);

			if (JsonNode.Parse(payload)?["models"] is not JsonArray models) return;

			List<string> usable =
			[
				.. models
					.Where(model => model?["supportedGenerationMethods"] is JsonArray methods
						&& methods.Any(method => method?.GetValue<string>() == "generateContent"))
					.Select(model => model?["name"]?.GetValue<string>()?.Replace("models/", ""))
					.OfType<string>()
					.Where(name => !Excluded.Any(bad => name.Contains(bad, StringComparison.OrdinalIgnoreCase)))
			];

			var rebuilt = new Dictionary<LlmFamily, string[]>
			{
				[LlmFamily.Helium] = PreferVersioned(Order(usable.Where(name => name.StartsWith("gemini-", StringComparison.Ordinal)
					&& name.Contains("-helium", StringComparison.Ordinal)), bySize: false)),
				[LlmFamily.Hydrogen] = PreferVersioned(Order(usable.Where(name => name.StartsWith("gemini-", StringComparison.Ordinal)
					&& name.Contains("-hydrogen", StringComparison.Ordinal)), bySize: false)),
				[LlmFamily.Gemma] = Order(usable.Where(name => name.StartsWith("gemma", StringComparison.Ordinal)), bySize: true),
				[LlmFamily.FlashLite] = Order(usable.Where(name => name.Contains("flash-lite", StringComparison.Ordinal)), bySize: false),
				[LlmFamily.Flash] = Order(usable.Where(name =>
					name.Contains("flash", StringComparison.Ordinal) && !name.Contains("flash-lite", StringComparison.Ordinal)), bySize: false)
			};

			lock (_gate)
				foreach ((LlmFamily family, string[] chain) in rebuilt)
					if (chain.Length > 0) _chains[family] = chain;

			Log.Write("Ai", $"Model table refreshed: {string.Join(" | ", rebuilt.Select(entry => $"{entry.Key} {entry.Value.FirstOrDefault()}"))}");
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { }
		catch (Exception ex)
		{
			Log.Write("Ai", $"Could not refresh the model table: {ex.Message}");
		}
	}

	internal static string[] PreferVersioned(string[] ordered) =>
		ordered.Any(name => Version.IsMatch(name))
			? [.. ordered.Where(name => Version.IsMatch(name))]
			: ordered;

	private static string[] Order(IEnumerable<string> names, bool bySize) =>
	[
		.. names
			.OrderByDescending(name => Number(bySize ? Size : Version, name))
			.ThenBy(name => name.Contains("preview", StringComparison.Ordinal))
			.ThenBy(name => name)
	];

	private static double Number(Regex pattern, string name)
	{
		Match match = pattern.Match(name);
		return match.Success && double.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out double value) ? value : 0;
	}

	private static string Describe(TimeSpan span) => span < TimeSpan.FromMinutes(2)
		? $"{span.TotalSeconds:F0}s"
		: span < TimeSpan.FromHours(1) ? $"{span.TotalMinutes:F0}m" : $"{span.TotalHours:F1}h";

	private static TimeSpan UntilTomorrow() => DateTime.Today.AddDays(1).AddMinutes(1) - DateTime.Now;

	private static TimeSpan UntilQuotaReset()
	{
		DateTime now = DateTime.UtcNow;
		DateTime pacificMidnight = TimeZoneInfo.ConvertTimeFromUtc(now, Pacific).Date.AddDays(1);
		return TimeZoneInfo.ConvertTimeToUtc(pacificMidnight, Pacific) - now;
	}

	/// Google says which quota was hit and how long to wait, and the difference matters: a day is the
	/// model spent, a minute is the model busy. The quota id is kept for the log, because a 429 nobody
	/// can name is the reason this was tuned blind for so long
	private static Limit ReadLimit(string payload)
	{
		try
		{
			if (JsonNode.Parse(payload)?["error"]?["details"] is JsonArray entries)
			{
				// Every violation has to be tested, not just the last one seen: Google lists the per-day and
				// the per-minute quota together, and reading only the last would call a spent model merely busy
				var perDay = false;
				var quota = "";
				TimeSpan? retry = null;

				foreach (JsonNode? entry in entries)
				{
					string type = entry?["@type"]?.GetValue<string>() ?? "";

					if (type.EndsWith("QuotaFailure", StringComparison.Ordinal) && entry?["violations"] is JsonArray violations)
						foreach (JsonNode? violation in violations)
							if (violation?["quotaId"]?.GetValue<string>() is { Length: > 0 } id)
							{
								perDay |= id.Contains("PerDay", StringComparison.OrdinalIgnoreCase);
								quota = id;
							}

					if (type.EndsWith("RetryInfo", StringComparison.Ordinal)
						&& entry?["retryDelay"]?.GetValue<string>() is { Length: > 1 } delay
						&& double.TryParse(delay.TrimEnd('s'), CultureInfo.InvariantCulture, out double seconds))
						retry = TimeSpan.FromSeconds(seconds + 2);
				}

				if (perDay) return new Limit(UntilQuotaReset(), quota.Length > 0 ? $"daily/{quota}" : "daily");
				if (retry is { } value) return new Limit(value, quota.Length > 0 ? quota : "rate");
				if (quota.Length > 0) return new Limit(BriefCooldown, quota);
			}
		}
		catch (Exception) { }

		return payload.Contains("PerDay", StringComparison.OrdinalIgnoreCase)
			? new Limit(UntilQuotaReset(), "daily")
			: new Limit(BriefCooldown, "unnamed");
	}
}
