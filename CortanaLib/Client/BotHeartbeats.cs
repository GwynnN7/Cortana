using CortanaLib.Contracts;

namespace CortanaLib.Client;

public static class BotHeartbeats
{
	public static async Task Send(CortanaClient client, Func<BotHeartbeat> measure, CancellationToken token)
	{
		using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
		try
		{
			do
			{
				using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
				deadline.CancelAfter(TimeSpan.FromSeconds(5));
				await client.ReportBotHealth(measure(), deadline.Token);
			}
			while (await timer.WaitForNextTickAsync(token));
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { }
	}
}
