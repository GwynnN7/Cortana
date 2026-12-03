using System.Security.Cryptography;
using CortanaKernel.Application;
using CortanaLib.Contracts;
using System.Text;
using CortanaKernel.Domain.Common;
using CortanaLib.Primitives;
using CortanaLib.Runtime;
using Microsoft.Extensions.Primitives;

namespace CortanaKernel.Api;

public enum ApiAccess
{
	Public,
	ReadOnly,
	Sensitive,
	NotificationIngest
}

public sealed record ApiAccessMetadata(ApiAccess Access);

public static class ApiAccessExtensions
{
	internal static ApiAccess For(Endpoint? endpoint) =>
		endpoint?.Metadata.GetMetadata<ApiAccessMetadata>()?.Access ?? ApiAccess.ReadOnly;

	public static TBuilder Access<TBuilder>(this TBuilder builder, ApiAccess access) where TBuilder : IEndpointConventionBuilder
	{
		builder.WithMetadata(new ApiAccessMetadata(access));
		return builder;
	}
}

public sealed class ApiKeyGate
{
	private readonly byte[]? _key;

	internal ApiKeyGate(string? configured) => _key = string.IsNullOrEmpty(configured) ? null : Encoding.UTF8.GetBytes(configured);

	public bool IsConfigured => _key != null;

	public bool Matches(StringValues provided)
	{
		if (_key == null) return false;

		string value = provided.ToString();
		if (string.IsNullOrEmpty(value)) return false;

		return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), _key);
	}

	public static ApiKeyGate FromEnvironment()
	{
		var gate = new ApiKeyGate(CortanaEnvironment.Read("CORTANA_API_KEY"));

		Log.Write("Api", gate.IsConfigured
			? "An API key is required for application routes"
			: "CORTANA_API_KEY is not set, so application routes are disabled");

		return gate;
	}
}

public static class ApiKeyMiddleware
{
	public static IApplicationBuilder UseCortanaApiAccess(this IApplicationBuilder app, ApiKeyGate gate)
	{
		var producer = new ApiKeyGate(CortanaEnvironment.Read("CORTANA_NOTIFICATION_KEY"));
		return app.Use(async (context, next) =>
		{
			Endpoint? endpoint = context.GetEndpoint();
			ApiAccess access = ApiAccessExtensions.For(endpoint);

			if (endpoint is null || access == ApiAccess.Public || HttpMethods.IsOptions(context.Request.Method))
			{
				await next(context);
				return;
			}
			if (access == ApiAccess.NotificationIngest &&
				context.Request.Headers.TryGetValue("X-Api-Key", out StringValues notificationKey) && producer.Matches(notificationKey))
			{
				await next(context);
				return;
			}

			if (!gate.IsConfigured)
			{
				await Deny(context, StatusCodes.Status503ServiceUnavailable, "CORTANA_API_KEY is not configured on the server, so this route is disabled");
				return;
			}

			if (!context.Request.Headers.TryGetValue("X-Api-Key", out StringValues provided) || !gate.Matches(provided))
			{
				await Deny(context, StatusCodes.Status401Unauthorized, "A valid X-Api-Key header is required");
				return;
			}

			bool count = access == ApiAccess.Sensitive;
			if (!count)
			{
				await next(context);
				return;
			}

			bool success = false;
			try
			{
				await next(context);
				success = context.Response.StatusCode is >= 200 and < 300;
			}
			finally
			{
				context.RequestServices.GetRequiredService<IntegrationHealth>()
					.Visit(RequestOrigin.From(context.Request).Surface, success);
			}
		});
	}

	private static async Task Deny(HttpContext context, int status, string detail)
	{
		context.Response.StatusCode = status;

		if (context.Request.Headers.Accept.Contains("text/plain"))
		{
			context.Response.ContentType = "text/plain";
			await context.Response.WriteAsync(detail);
			return;
		}

		context.Response.ContentType = "application/problem+json";
		await context.Response.WriteAsJsonAsync(
			new ProblemResponse(status == StatusCodes.Status401Unauthorized ? "Unauthorized" : "Unavailable", status, detail, context.Request.Path),
			CortanaEnvironment.WireJson);
	}
}

public static class RequestOrigin
{
	private const string Header = "X-Cortana-Surface";

	/// Clients declare which surface they are and the Kernel decides what that is allowed to do
	public static CommandOrigin From(HttpRequest request)
	{
		string value = request.Headers.TryGetValue(Header, out StringValues surface) ? surface.ToString() : "";
		return Enum.TryParse(value, true, out CommandSurface parsed) && Enum.IsDefined(parsed)
			? CommandOrigin.User(parsed)
			: CommandOrigin.User(CommandSurface.Api);
	}
}
