using System.Text.Json.Nodes;
using CortanaKernel.Domain.Ai;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Ai;

public sealed class GeminiProvider : IAiProvider
{
	private const int MaxToolRounds = 6;
	private static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(15);
	private static readonly TimeSpan OverloadCooldown = TimeSpan.FromMinutes(2);
	private static readonly LlmFamily[] ChatFamilies = [LlmFamily.Helium, LlmFamily.Hydrogen, LlmFamily.Flash, LlmFamily.FlashLite, LlmFamily.Gemma];

	private static readonly IReadOnlyDictionary<LlmFamily, string> DisplayNames = new Dictionary<LlmFamily, string>
	{
		[LlmFamily.Helium] = "Helium",
		[LlmFamily.Hydrogen] = "Hydrogen",
		[LlmFamily.Flash] = "Flash",
		[LlmFamily.FlashLite] = "Flash Lite",
		[LlmFamily.Gemma] = "Gemma"
	};

	private readonly ModelCatalogue _catalogue;
	private readonly AiSettingsStore _settings;
	private readonly HttpClient _http;
	private readonly TimeSpan _attemptTimeout;

	public GeminiProvider(ModelCatalogue catalogue, AiSettingsStore settings)
		: this(catalogue, settings, new HttpClient { Timeout = TimeSpan.FromSeconds(90) }, DefaultAttemptTimeout) { }

	internal GeminiProvider(ModelCatalogue catalogue, AiSettingsStore settings, HttpClient http, TimeSpan? attemptTimeout = null)
	{
		_catalogue = catalogue;
		_settings = settings;
		_http = http;
		_attemptTimeout = attemptTimeout ?? DefaultAttemptTimeout;
	}

	public bool IsConfigured => !string.IsNullOrWhiteSpace(CortanaEnvironment.Read("CORTANA_GEMINI_KEY"));

	private LlmFamily Family => Enum.TryParse(_settings.Model, true, out LlmFamily family) && DisplayNames.ContainsKey(family)
		? family : LlmFamily.Helium;

	public string ModelName => DisplayNames[Family];

	public IReadOnlyList<ModelView> Models() =>
	[
		.. DisplayNames.Select(entry => new ModelView(
			entry.Key, entry.Value, _catalogue.Current(entry.Key), entry.Key == Family, _catalogue.FamilyAvailable(entry.Key)))
	];

	public Result<string> SelectModel(string model)
	{
		string cleaned = model.Replace(" ", "");

		foreach ((LlmFamily family, string name) in DisplayNames)
		{
			if (!name.Replace(" ", "").Equals(cleaned, StringComparison.OrdinalIgnoreCase) &&
				!family.ToString().Equals(cleaned, StringComparison.OrdinalIgnoreCase)) continue;

			if (!_settings.SetModel(family.ToString())) return Result.Fail<string>("Could not save the selected model");
			return Result.Ok($"Model set to {name} ({_catalogue.Current(family)})");
		}

		return Result.Fail<string>($"Unknown model '{model}'. Valid models: {string.Join(", ", DisplayNames.Values)}");
	}

	public async Task<Result<string>> Complete(AiRequest request, Func<AiToolCall, Task<string>> invokeTool, CancellationToken token = default)
	{
		string? key = CortanaEnvironment.Read("CORTANA_GEMINI_KEY");
		if (string.IsNullOrWhiteSpace(key)) return Result.Fail<string>("CORTANA_GEMINI_KEY is not configured");

		string[] models = _catalogue.Candidates(request.Families is { Count: > 0 } families
			? families
			: request.Model is { } explicitModel
				? [explicitModel]
				: ChatFamilies.SkipWhile(option => option != Family));
		var modelIndex = 0;
		var toolTurns = new List<(int ContentIndex, int ModelIndex)>();

		JsonArray declarations = Declarations(request.Tools);
		var contents = new JsonArray();

		foreach (ChatMessage message in request.History)
			contents.Add(Turn(message.Role == ChatRole.User ? "user" : "model", message.Text));

		contents.Add(Turn("user", request.Message));

		for (var round = 0; round <= MaxToolRounds; round++)
		{
			var body = new JsonObject
			{
				["system_instruction"] = new JsonObject { ["parts"] = new JsonArray { new JsonObject { ["text"] = request.SystemPrompt } } },
				["contents"] = contents.DeepClone(),
				["generationConfig"] = new JsonObject { ["temperature"] = request.Temperature, ["maxOutputTokens"] = 1500 }
			};

			if (declarations.Count > 0)
				body["tools"] = new JsonArray { new JsonObject { ["functionDeclarations"] = declarations.DeepClone() } };

			(string payload, int status, int index) = await Send(body, key, models, modelIndex, toolTurns, token);
			modelIndex = index;
			if (status != 200)
			{
				if (modelIndex == models.Length) return Result.Fail<string>("All eligible models are temporarily unavailable, try again later");
				Log.Error("Ai", $"{status} {Detail(payload)}");
				return Result.Fail<string>($"The language model returned {status}");
			}

			JsonNode root = JsonNode.Parse(payload) ?? new JsonObject();

			if (root["promptFeedback"]?["blockReason"]?.GetValue<string>() is { } blocked)
				return Result.Fail<string>($"The language model refused that one ({blocked})");

			if (root["candidates"] is not JsonArray { Count: > 0 } candidates) return Result.Fail<string>("The language model returned no answer");

			JsonNode? candidate = candidates[0];
			JsonArray parts = candidate?["content"]?["parts"]?.DeepClone().AsArray() ?? [];
			contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts.DeepClone() });

			JsonArray results = await RunTools(parts, invokeTool);
			if (results.Count > 0)
			{
				toolTurns.Add((contents.Count - 1, modelIndex));
				contents.Add(new JsonObject { ["role"] = "user", ["parts"] = results });
				continue;
			}

			if (candidate?["finishReason"]?.GetValue<string>() is { } finish and ("SAFETY" or "RECITATION" or "PROHIBITED_CONTENT"))
				return Result.Fail<string>($"The language model stopped early ({finish})");

			string reply = string.Concat(parts.Where(part => part?["thought"]?.GetValue<bool>() != true)
				.Select(part => part?["text"]?.GetValue<string>()));
			return string.IsNullOrWhiteSpace(reply)
				? Result.Fail<string>("The language model returned an empty answer")
				: Result.Ok(reply.Trim());
		}

		return Result.Fail<string>("I got stuck checking the house, try asking again");
	}

	private async Task<(string Payload, int Status, int Index)> Send(
		JsonObject body, string key, string[] models, int start, List<(int ContentIndex, int ModelIndex)> toolTurns, CancellationToken token)
	{
		for (int index = start; index < models.Length; index++)
		{
			token.ThrowIfCancellationRequested();
			string model = models[index];
			if (!_catalogue.Available(model)) continue;

			JsonNode modelBody = body;
			bool gemini4 = model.StartsWith("gemini-4-", StringComparison.Ordinal);
			bool remapTools = toolTurns.Any(turn => turn.ModelIndex != index);
			if (gemini4 || remapTools)
			{
				modelBody = body.DeepClone();
				if (gemini4 && modelBody["generationConfig"] is JsonObject config)
					config["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "LOW" };
			}
			if (remapTools)
			{
				bool gemini = model.StartsWith("gemini-", StringComparison.Ordinal);
				foreach ((int contentIndex, int modelIndex) in toolTurns)
				{
					if (modelIndex == index) continue;
					var parts = modelBody["contents"]![contentIndex]!["parts"]!.AsArray();
					for (int partIndex = parts.Count - 1; partIndex >= 0; partIndex--)
					{
						if (parts[partIndex] is not JsonObject part) continue;
						if (part["thought"]?.GetValue<bool>() == true)
						{
							parts.RemoveAt(partIndex);
							continue;
						}

						// Carry the completed tool call across models without forwarding opaque thought state.
						part.Remove("thoughtSignature");
						if (gemini && part["functionCall"] is not null)
							part["thoughtSignature"] = "skip_thought_signature_validator";
					}
				}
			}

			using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
			attempt.CancelAfter(_attemptTimeout);

			HttpResponseMessage response;
			string payload;
			try
			{
				response = await _http.PostAsJsonAsync(
					$"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={key}", modelBody, attempt.Token);
				using (response)
					payload = await response.Content.ReadAsStringAsync(attempt.Token);
			}
			catch (OperationCanceledException) when (attempt.IsCancellationRequested && !token.IsCancellationRequested)
			{
				Log.Write("Ai", $"{model} timed out after {_attemptTimeout.TotalSeconds:0}s, trying next model");
				_catalogue.Penalise(model, "", OverloadCooldown);
				continue;
			}

			if (response.IsSuccessStatusCode) return (payload, 200, index);

			var status = (int)response.StatusCode;
			if (status is not (404 or 408 or 429 or 500 or 502 or 503 or 504)) return (payload, status, index);

			Log.Write("Ai", $"{model} returned {status}: {Detail(payload)}");
			var retry = response.Headers.RetryAfter;
			TimeSpan? wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
			if (status is 408 or 500 or 502 or 503 or 504 && (wait is null || wait < OverloadCooldown))
				wait = OverloadCooldown;
			_catalogue.Penalise(model, payload, wait);
		}

		return ("", 429, models.Length);
	}

	private static async Task<JsonArray> RunTools(JsonArray parts, Func<AiToolCall, Task<string>> invokeTool)
	{
		var results = new JsonArray();

		foreach (JsonNode? part in parts)
		{
			if (part?["functionCall"] is not JsonObject call) continue;

			string name = call["name"]?.GetValue<string>() ?? "";
			var arguments = new Dictionary<string, string>();

			if (call["args"] is JsonObject raw)
				foreach ((string key, JsonNode? value) in raw)
					arguments[key] = value?.GetValueKind() == System.Text.Json.JsonValueKind.String
						? value.GetValue<string>()
						: value?.ToJsonString().Trim('"') ?? "";

			string outcome = await invokeTool(new AiToolCall(name, arguments));

			var response = new JsonObject
			{
				["name"] = name,
				["response"] = new JsonObject { ["result"] = outcome }
			};
			if (call["id"] is { } id) response["id"] = id.DeepClone();
			results.Add(new JsonObject { ["functionResponse"] = response });
		}

		return results;
	}

	private static JsonObject Turn(string role, string text) =>
		new() { ["role"] = role, ["parts"] = new JsonArray { new JsonObject { ["text"] = text } } };

	/// Gemini wants a trimmed JSON Schema so the descriptors are translated
	private static JsonArray Declarations(IReadOnlyList<AiToolDescriptor> tools)
	{
		var declarations = new JsonArray();

		foreach (AiToolDescriptor tool in tools)
		{
			var declaration = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description };

			if (tool.Parameters.Count > 0)
			{
				var properties = new JsonObject();
				var required = new JsonArray();

				foreach (AiToolParameter parameter in tool.Parameters)
				{
					properties[parameter.Name] = new JsonObject
					{
						["type"] = parameter.Type switch
						{
							AiParameterType.Integer => "integer",
							AiParameterType.Number => "number",
							AiParameterType.Boolean => "boolean",
							_ => "string"
						},
						["description"] = parameter.Description
					};

					if (parameter.Required) required.Add(parameter.Name);
				}

				var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
				if (required.Count > 0) schema["required"] = required;
				declaration["parameters"] = schema;
			}

			declarations.Add(declaration);
		}

		return declarations;
	}

	private static string Detail(string payload)
	{
		try
		{
			return JsonNode.Parse(payload)?["error"]?["message"]?.GetValue<string>() ?? payload;
		}
		catch (System.Text.Json.JsonException)
		{
			return payload;
		}
	}
}
