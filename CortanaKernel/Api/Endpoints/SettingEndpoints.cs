using CortanaKernel.Application;
using CortanaKernel.Domain.Ai;
using CortanaLib.Contracts;
using CortanaLib.Primitives;

namespace CortanaKernel.Api.Endpoints;

public static class SettingEndpoints
{
	public static void MapSettingEndpoints(this IEndpointRouteBuilder app)
	{
		RouteGroupBuilder group = app.MapGroup("/settings").WithTags("Settings");

		// Tuning belongs to saved configuration and stays accessible while its module is off.
		group.MapGet("/tuning", (AiSettingsStore tuning) => ApiResults.Json(new AiSettingListResponse(tuning.All())))
			.Access(ApiAccess.ReadOnly).Produces<AiSettingListResponse>();

		group.MapPost("/tuning/{setting}", (string setting, NumberRequest body, AiSettingsStore tuning, HttpRequest request) =>
			ApiResults.TryParse(setting, out AiSettingKey key)
				? ApiResults.From(request, tuning.Write(key, body.Value))
				: ApiResults.Unknown<AiSettingKey>(request, "Setting", setting))
			.Access(ApiAccess.Sensitive);

		group.MapGet("", (SettingsService settings, HttpRequest request) =>
			{
				IReadOnlyList<SettingView> all = settings.All();
				return ApiResults.Ok(request, string.Join("\n", all.Select(view => $"{view.Setting}: {view.Value}{view.Unit}")), all);
			})
			.Access(ApiAccess.ReadOnly).WithSummary("Every automation setting").Produces<IReadOnlyList<SettingView>>();

		group.MapGet("/{setting}", (string setting, SettingsService settings, HttpRequest request) =>
			{
				if (!ApiResults.TryParse(setting, out SettingKey parsed)) return ApiResults.Unknown<SettingKey>(request, "Setting", setting);
				if (!settings.IsAvailable(parsed)) return ApiResults.NotFound(request, $"'{setting}' is managed through module controls");

				SettingView view = settings.Read(parsed);
				return ApiResults.Ok(request, $"{view.Setting}: {view.Value}{view.Unit}", view);
			})
			.Access(ApiAccess.ReadOnly).WithSummary("One automation setting").Produces<SettingView>();

		group.MapPost("/{setting}", (string setting, SettingRequest body, SettingsService settings, HttpRequest request) =>
			{
				if (!ApiResults.TryParse(setting, out SettingKey parsed)) return ApiResults.Unknown<SettingKey>(request, "Setting", setting);

				return ApiResults.From(request, settings.Write(parsed, body.Value),
					value => ($"{parsed}: {value}", settings.Read(parsed)));
			})
			.Access(ApiAccess.Sensitive).WithSummary("Updates a setting. On/Off settings accept On, Off or Toggle")
			.Produces<SettingView>();
	}
}
