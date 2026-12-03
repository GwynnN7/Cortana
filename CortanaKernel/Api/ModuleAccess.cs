using CortanaKernel.Application;

namespace CortanaKernel.Api;

public sealed record ModuleAccess(string Id);

internal static class ModuleAccessMiddleware
{
	public static IApplicationBuilder UseModuleAccess(this IApplicationBuilder app)
	{
		return app.Use(async (context, next) =>
		{
			ModuleAccess? access = context.GetEndpoint()?.Metadata.GetMetadata<ModuleAccess>();
			if (access is null)
			{
				await next(context);
				return;
			}

			KernelModules modules = context.RequestServices.GetRequiredService<KernelModules>();
			using KernelModules.Lease? lease = modules.TryAcquire(access.Id);
			if (lease is null)
			{
				await ApiResults.Unavailable(context.Request, $"Module '{access.Id}' is unavailable").ExecuteAsync(context);
				return;
			}

			CancellationToken client = context.RequestAborted;
			using var request = CancellationTokenSource.CreateLinkedTokenSource(client, lease.Token);
			context.RequestAborted = request.Token;
			try { await next(context); }
			catch (OperationCanceledException) when (lease.Token.IsCancellationRequested && !client.IsCancellationRequested && !context.Response.HasStarted)
			{
				context.RequestAborted = client;
				await ApiResults.Unavailable(context.Request, $"Module '{access.Id}' is stopping").ExecuteAsync(context);
			}
			finally { context.RequestAborted = client; }
		});
	}
}
