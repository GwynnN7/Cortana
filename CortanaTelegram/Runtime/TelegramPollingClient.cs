using CortanaLib.Contracts;
using CortanaLib.Runtime;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;

namespace CortanaTelegram.Runtime;

internal sealed class TelegramPollingClient(string token, TimeProvider clock, HttpClient? http = null)
	: TelegramBotClient(token, http)
{
	private readonly Lock _gate = new();
	private BotHeartbeat _health = new(false, null, 0);
	private DateTimeOffset _lastLogged;

	public BotHeartbeat Health
	{
		get { lock (_gate) return _health; }
	}

	public override async Task<TResponse> SendRequest<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
	{
		TResponse response = await base.SendRequest(request, cancellationToken);
		if (request is GetUpdatesRequest)
		{
			lock (_gate)
			{
				if (_health.RecentFailures > 0) Log.Write("Telegram", $"Polling recovered after {_health.RecentFailures} failures");
				_health = new BotHeartbeat(true, clock.GetUtcNow(), 0);
			}
		}

		return response;
	}

	public async Task Poll(Func<ITelegramBotClient, Telegram.Bot.Types.Update, CancellationToken, Task> handle,
		CancellationToken token)
	{
		while (!token.IsCancellationRequested)
		{
			try
			{
				await this.ReceiveAsync(new DefaultUpdateHandler(handle, HandlePollingError), new ReceiverOptions
				{
					DropPendingUpdates = Health.LastSuccess is null
				}, token);
				return;
			}
			catch (Exception ex) when (!token.IsCancellationRequested)
			{
				// The initial drop-pending call is outside the library's error callback.
				await HandlePollingError(this, ex, HandleErrorSource.PollingError, token);
			}
		}
	}

	private Task HandlePollingError(ITelegramBotClient client, Exception error, HandleErrorSource source, CancellationToken token)
	{
		string detail = error is ApiRequestException api ? $"HTTP {api.ErrorCode}" : error.GetType().Name;
		if (source != HandleErrorSource.PollingError)
		{
			Log.Error("Telegram", $"Update handler failed: {detail}");
			return Task.CompletedTask;
		}

		int failures;
		lock (_gate)
		{
			DateTimeOffset now = clock.GetUtcNow();
			failures = _health.RecentFailures + 1;
			_health = _health with { Connected = false, RecentFailures = failures };
			if (failures == 1 || now - _lastLogged >= TimeSpan.FromMinutes(1))
			{
				Log.Error("Telegram", $"Polling failed {failures} time(s). Last failure: {detail}");
				_lastLogged = now;
			}
		}

		int backoff = Math.Min(30, 1 << Math.Min(failures - 1, 5));
		int retryAfter = (error as ApiRequestException)?.Parameters?.RetryAfter ?? 0;
		return Task.Delay(TimeSpan.FromSeconds(Math.Max(backoff, retryAfter)), clock, token);
	}
}
