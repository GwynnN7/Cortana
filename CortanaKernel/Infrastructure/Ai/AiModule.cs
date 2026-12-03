using CortanaKernel.Application;

namespace CortanaKernel.Infrastructure.Ai;

public sealed class AiModule(ModelCatalogue models) : IKernelModule
{
	public const string Key = "ai";
	private Task? _refresh;

	public string Id => Key;
	public string Name => "AI";
	public string Purpose => "Conversation and model tools";
	public bool EnabledByDefault => true;
	public Task? Completion => _refresh;

	public Task StartAsync(CancellationToken lifetime)
	{
		_refresh = models.RunAsync(lifetime);
		return Task.CompletedTask;
	}

	public async Task StopAsync()
	{
		Task? refresh = _refresh;
		_refresh = null;
		if (refresh is not null) await refresh;
	}
}
