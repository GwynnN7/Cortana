using CortanaKernel.Domain.Ai;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.Settings;
using CortanaKernel.Domain.Volition;
using CortanaKernel.Infrastructure.Ai;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Application;

/// The one place Cortana decides to speak without being asked
public sealed class VolitionService(
	VolitionStore store,
	SettingsStore settings,
	AiSettingsStore aiSettings,
	AutomationService automation,
	HistoryService history,
	Lazy<AiService> ai,
	KernelModules modules,
	NotificationService notifications,
	IEventBus bus)
{
	private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

	public VolitionState State => store.State;
	public bool Enabled => modules.IsEnabled(ModuleIds.Volition);
	public string Status => !Enabled ? "Off until enabled" : VolitionRules.Quiet(State, DateTimeOffset.Now)
		? State.QuietUntil == DateTimeOffset.MaxValue ? "Quiet until resumed" : $"Quiet until {State.QuietUntil:HH:mm}"
		: "Free to speak";

	public Result<string> Quiet(int minutes)
	{
		if (minutes is < 0 or > 1440) return Result.Fail<string>("Between 1 and 1440 minutes, or 0 to stay quiet until resumed");

		DateTimeOffset until = minutes == 0 ? DateTimeOffset.MaxValue : DateTimeOffset.Now.AddMinutes(minutes);
		if (!store.Update(state => state with { QuietUntil = until })) return Result.Fail<string>("Could not save quiet time");
		bus.Publish(new VolitionChanged(DateTimeOffset.Now));

		return Result.Ok(Status);
	}

	public Result<string> Speak()
	{
		if (!store.Update(state => state with { QuietUntil = null })) return Result.Fail<string>("Could not end quiet time");
		bus.Publish(new VolitionChanged(DateTimeOffset.Now));
		return Result.Ok(Enabled ? "Quiet period ended" : "Quiet period ended; volition remains off until enabled");
	}

	internal async Task Run(CancellationToken stoppingToken)
	{
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				await Task.Delay(Tick, stoppingToken);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			try
			{
				DateTimeOffset now = DateTimeOffset.Now;

				await RunOnce(now, stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				Log.Error("Volition", ex.Message);
			}
		}
	}

	private async Task RunOnce(DateTimeOffset now, CancellationToken token = default)
	{
		token.ThrowIfCancellationRequested();
		try { await Consider(now, token); }
		catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
		await WrapUp(now, token);
	}

	private bool CanSpeak(DateTimeOffset now) =>
		VolitionRules.CanSpeak(store.State, now, Enabled, automation.View().SleepMode);

	private async Task Consider(DateTimeOffset now, CancellationToken token)
	{
		int morning = settings.Number(SettingKey.MorningHour);
		if (!VolitionRules.ShouldGreet(store.State, now, morning, automation.View().SleepMode,
			Enabled, settings.Flag(SettingKey.MorningGreetingEnabled))) return;

		using KernelModules.Lease? lease = modules.TryAcquire(AiModule.Key);
		if (lease is null) return;
		using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
		token = operation.Token;
		token.ThrowIfCancellationRequested();

		if (!store.Update(state => state with { LastGreeted = DateOnly.FromDateTime(now.LocalDateTime) })) return;

		string greeting = await Compose(now, token);
		token.ThrowIfCancellationRequested();
		if (!CanSpeak(DateTimeOffset.Now) || !settings.Flag(SettingKey.MorningGreetingEnabled)) return;

		if (!store.Update(state => state with { LastSpokeAt = DateTimeOffset.Now })) return;

		notifications.Raise(NotificationSource.Cortana, greeting, NotificationLevel.Warning, reason: "the first morning greeting of the day", type: "morning-greeting", category: NotificationCategory.Message);
	}

	/// Optionally announce the day from the recorded history.
	private async Task WrapUp(DateTimeOffset now, CancellationToken token)
	{
		if (!settings.Flag(SettingKey.WrapupEnabled)) return;
		if (!VolitionRules.ShouldWrapUp(store.State, now, aiSettings.Integer(AiSettingKey.WrapupHour))) return;

		if (!CanSpeak(now)) return;
		using KernelModules.Lease? historyAccess = modules.TryAcquire(ModuleIds.History);
		using KernelModules.Lease? lease = modules.TryAcquire(AiModule.Key);
		if (historyAccess is null || lease is null) return;
		if (!store.Update(state => state with { LastWrapped = DateOnly.FromDateTime(now.LocalDateTime) })) return;
		if (Random.Shared.NextDouble() >= aiSettings.Number(AiSettingKey.WrapupChance)) return;
		using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
		try
		{
			operation.Token.ThrowIfCancellationRequested();
			IReadOnlyList<string> digest = history.Digest(now.Date, now);
			historyAccess.Dispose();
			if (digest.Count == 0) return;

			string summary = await ai.Value.Compose(AiPromptKey.DailyWrapUp, string.Join("\n", digest),
				Lately(now.Date, 10), "", operation.Token);

			operation.Token.ThrowIfCancellationRequested();
			if (summary.Length == 0 || !CanSpeak(DateTimeOffset.Now) || !settings.Flag(SettingKey.WrapupEnabled)) return;

			if (!store.Update(state => state with { LastSpokeAt = now })) return;

			notifications.Raise(NotificationSource.Cortana, summary, NotificationLevel.Warning, reason: "the daily wrap-up", type: "daily-wrap-up", category: NotificationCategory.Message);
		}
		catch (OperationCanceledException) when (lease.Token.IsCancellationRequested && !token.IsCancellationRequested) { }
	}

	private Task<string> Compose(DateTimeOffset now, CancellationToken token) =>
		ai.Value.Compose(AiPromptKey.MorningGreeting, string.Join("\n", HistoryDigest(now.AddHours(-8), now)),
			Lately(now.AddDays(-1), 8), Greeting(now), token);

	private IReadOnlyList<string> HistoryDigest(DateTimeOffset from, DateTimeOffset to)
	{
		using KernelModules.Lease? lease = modules.TryAcquire(ModuleIds.History);
		return lease is null ? [] : history.Digest(from, to);
	}

	/// The digest is what the house measured. This is what was actually said, and a plan only ever
	/// lives here - away for a few days, a bad night, an early start. A greeting composed from
	/// sensors alone greets whoever the thermometer thinks is in the room
	private string Lately(DateTimeOffset since, int turns)
	{
		string[] spoken =
		[
			.. ai.Value.History(Conversations.Web)
				.Where(turn => turn.At >= since)
				.TakeLast(turns)
				.Select(turn => $"{(turn.Mine ? "gwynn7" : "you")}: {turn.Text}")
		];

		return spoken.Length == 0 ? "" : "\nAnd this is what was said between you:\n" + string.Join("\n", spoken);
	}

	private string Greeting(DateTimeOffset now)
	{
		var parts = new List<string> { now.Hour < 12 ? "Good morning" : "Morning" };

		if (automation.View().WarningActive) parts.Add("a warning is firing");

		return string.Join(", ", parts);
	}
}
