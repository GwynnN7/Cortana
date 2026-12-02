namespace CortanaKernel.Domain.Ai;

internal sealed class ConversationTurns
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, TurnGate> _conversations = new();

	internal int Count
	{
		get { lock (_gate) return _conversations.Count; }
	}

	public async Task<T> Run<T>(string? conversation, Func<Task<T>> turn, CancellationToken token)
	{
		if (conversation is null) return await turn();

		TurnGate entry;
		lock (_gate)
		{
			if (!_conversations.TryGetValue(conversation, out entry!))
				_conversations[conversation] = entry = new TurnGate();
			entry.Users++;
		}

		try
		{
			await entry.Lock.WaitAsync(token);
			try { return await turn(); }
			finally { entry.Lock.Release(); }
		}
		finally
		{
			lock (_gate)
			{
				if (--entry.Users == 0)
				{
					_conversations.Remove(conversation);
					entry.Lock.Dispose();
				}
			}
		}
	}

	private sealed class TurnGate
	{
		public SemaphoreSlim Lock { get; } = new(1, 1);
		public int Users { get; set; }
	}
}
