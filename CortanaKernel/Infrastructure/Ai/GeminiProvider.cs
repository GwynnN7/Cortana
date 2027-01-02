using System.Text;
using System.Text.Json.Nodes;
using CortanaKernel.Domain.Ai;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Ai;

public sealed class GeminiProvider : IAiProvider
{
	private const int MaxToolRounds = 6;
	private static readonly TimeSpan DefaultFirstChunkTimeout = TimeSpan.FromSeconds(25);
	private static readonly TimeSpan DefaultChunkTimeout = TimeSpan.FromSeconds(15);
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
	private readonly TimeSpan _firstChunkTimeout;
	private readonly TimeSpan _chunkTimeout;

	public GeminiProvider(ModelCatalogue catalogue, AiSettingsStore settings)
		: this(catalogue, settings, new HttpClient { Timeout = Timeout.InfiniteTimeSpan }) { }

	internal GeminiProvider(ModelCatalogue catalogue, AiSettingsStore settings, HttpClient http, TimeSpan? attemptTimeout = null)
	{
		_catalogue = catalogue;
		_settings = settings;
		_http = http;
		_firstChunkTimeout = attemptTimeout ?? DefaultFirstChunkTimeout;
		_chunkTimeout = attemptTimeout ?? DefaultChunkTimeout;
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

	public async Task<Result<string>> Complete(
		AiRequest request,
		Func<AiToolCall, Task<string>> invokeTool,
		CancellationToken token = default,
		Func<string, Task>? onChunk = null)
	{
		string? key = CortanaEnvironment.Read("CORTANA_GEMINI_KEY");
		if (string.IsNullOrWhiteSpace(key)) return Result.Fail<string>("CORTANA_GEMINI_KEY is not configured");

		ModelCandidate[] candidates = _catalogue.Ranked(request.Families is { Count: > 0 } families
			? families
			: request.Model is { } explicitModel
				? [explicitModel]
				: ChatFamilies.SkipWhile(option => option != Family));
		var modelIndex = 0;
		var skippedFamilies = new HashSet<LlmFamily>();
		var toolTurns = new List<(int ContentIndex, int ModelIndex)>();
		var emittedAcrossRounds = false;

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

			StreamOutcome stream = await Send(body, key, candidates, modelIndex, skippedFamilies, toolTurns, onChunk, emittedAcrossRounds, token);
			modelIndex = stream.ModelIndex;
			if (stream.Error is { } error) return Result.Fail<string>(error);

			contents.Add(new JsonObject { ["role"] = "model", ["parts"] = stream.Parts.DeepClone() });

			JsonArray results = await RunTools(stream.Parts, invokeTool);
			if (results.Count > 0)
			{
				toolTurns.Add((contents.Count - 1, modelIndex));
				contents.Add(new JsonObject { ["role"] = "user", ["parts"] = results });
				if (stream.StreamedText) emittedAcrossRounds = true;
				continue;
			}

			if (stream.FinishReason is "SAFETY" or "RECITATION" or "PROHIBITED_CONTENT")
				return Result.Fail<string>($"The language model stopped early ({stream.FinishReason})");

			return string.IsNullOrWhiteSpace(stream.Reply)
				? Result.Fail<string>("The language model returned an empty answer")
				: Result.Ok(stream.Reply.Trim());
		}

		return Result.Fail<string>("I got stuck checking the house, try asking again");
	}

	private sealed record StreamOutcome(JsonArray Parts, string Reply, string? FinishReason, int ModelIndex, bool StreamedText, string? Error = null)
	{
		public static StreamOutcome Fail(string error, int modelIndex) => new([], "", null, modelIndex, false, error);
	}

	private async Task<StreamOutcome> Send(
		JsonObject body,
		string key,
		ModelCandidate[] candidates,
		int start,
		HashSet<LlmFamily> skippedFamilies,
		List<(int ContentIndex, int ModelIndex)> toolTurns,
		Func<string, Task>? onChunk,
		bool emittedAcrossRounds,
		CancellationToken token)
	{
		for (int index = start; index < candidates.Length; index++)
		{
			token.ThrowIfCancellationRequested();
			ModelCandidate candidate = candidates[index];
			if (skippedFamilies.Contains(candidate.Family)) continue;
			string model = candidate.Model;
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
			attempt.CancelAfter(_firstChunkTimeout);

			var gotAnyChunk = false;
			var streamedThisRound = false;
			var emittedVisible = emittedAcrossRounds;
			var turnParts = new JsonArray();
			var reply = new StringBuilder();
			string? finishReason = null;

			try
			{
				using var requestMessage = new HttpRequestMessage(
					HttpMethod.Post,
					$"https://generativelanguage.googleapis.com/v1beta/models/{model}:streamGenerateContent?alt=sse&key={key}")
				{
					Content = new StringContent(modelBody.ToJsonString(), Encoding.UTF8, "application/json")
				};

				using HttpResponseMessage response = await _http.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, attempt.Token);

				if (!response.IsSuccessStatusCode)
				{
					string payload = await response.Content.ReadAsStringAsync(attempt.Token);
					var status = (int)response.StatusCode;
					if (status is not (404 or 408 or 429 or 500 or 502 or 503 or 504))
					{
						Log.Error("Ai", $"{status} {Detail(payload)}");
						return StreamOutcome.Fail($"The language model returned {status}", index);
					}

					Log.Write("Ai", $"{model} returned {status}: {Detail(payload)}");
					var retry = response.Headers.RetryAfter;
					TimeSpan? wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
					if (status is 408 or 500 or 502 or 503 or 504)
					{
						if (wait is null || wait < OverloadCooldown) wait = OverloadCooldown;
						_catalogue.Penalise(model, payload, wait);
						skippedFamilies.Add(candidate.Family);
					}
					else
					{
						// 429 (quota) and 404 (missing model) keep walking sibling models within the same family first.
						_catalogue.Penalise(model, payload, wait);
					}
					continue;
				}

				await using Stream stream = await response.Content.ReadAsStreamAsync(attempt.Token);
				using var reader = new StreamReader(stream);

				var dataBuffer = new StringBuilder();
				while (true)
				{
					if (gotAnyChunk) attempt.CancelAfter(_chunkTimeout);
					string? line = await reader.ReadLineAsync(attempt.Token);
					if (line is null)
					{
						if (dataBuffer.Length > 0)
						{
							string? blockError = await ProcessChunk(dataBuffer.ToString());
							if (blockError is not null) return StreamOutcome.Fail(blockError, index);
						}
						break;
					}

					if (line.StartsWith("data:", StringComparison.Ordinal))
					{
						if (dataBuffer.Length > 0) dataBuffer.Append('\n');
						dataBuffer.Append(line[5..].Trim());
					}
					else if (line.Length == 0 && dataBuffer.Length > 0)
					{
						string chunk = dataBuffer.ToString();
						dataBuffer.Clear();
						string? blockError = await ProcessChunk(chunk);
						if (blockError is not null) return StreamOutcome.Fail(blockError, index);
					}
				}

				if (!gotAnyChunk) return StreamOutcome.Fail("The language model returned no answer", index);
				return new StreamOutcome(turnParts, reply.ToString(), finishReason, index, streamedThisRound);
			}
			catch (OperationCanceledException) when (attempt.IsCancellationRequested && !token.IsCancellationRequested)
			{
				TimeSpan waited = gotAnyChunk ? _chunkTimeout : _firstChunkTimeout;
				_catalogue.Penalise(model, "", OverloadCooldown);
				if (streamedThisRound)
				{
					Log.Write("Ai", $"{model} stalled mid-stream after {waited.TotalSeconds:0}s");
					return StreamOutcome.Fail("The language model stopped responding mid-answer", index);
				}

				Log.Write("Ai", $"{model} timed out after {waited.TotalSeconds:0}s, trying next family");
				skippedFamilies.Add(candidate.Family);
				continue;
			}

			async Task<string?> ProcessChunk(string chunkJson)
			{
				JsonNode? root;
				try
				{
					root = JsonNode.Parse(chunkJson);
				}
				catch (System.Text.Json.JsonException)
				{
					return null;
				}
				if (root is null) return null;

				gotAnyChunk = true;

				if (root["promptFeedback"]?["blockReason"]?.GetValue<string>() is { } blocked)
					return $"The language model refused that one ({blocked})";

				if (root["candidates"] is not JsonArray { Count: > 0 } chunkCandidates) return null;

				JsonNode? first = chunkCandidates[0];
				if (first?["finishReason"]?.GetValue<string>() is { Length: > 0 } reason)
					finishReason = reason;

				if (first?["content"]?["parts"] is not JsonArray parts) return null;

				foreach (JsonNode? part in parts)
				{
					if (part is null) continue;
					turnParts.Add(part.DeepClone());

					if (part["thought"]?.GetValue<bool>() == true) continue;
					if (part["text"]?.GetValue<string>() is not { Length: > 0 } text) continue;

					reply.Append(text);
					if (onChunk is null) continue;

					string emit = !emittedVisible ? text.TrimStart() : text;
					if (emit.Length == 0) continue;

					if (!streamedThisRound && emittedAcrossRounds)
						await onChunk("\n");
					await onChunk(emit);
					emittedVisible = true;
					streamedThisRound = true;
				}

				return null;
			}
		}

		return StreamOutcome.Fail("All eligible models are temporarily unavailable, try again later", candidates.Length);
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
