using System.Text;
using System.Text.Json.Nodes;
using CortanaKernel.Domain.Ai;
using CortanaLib.Runtime;

namespace CortanaKernel.Infrastructure.Ai;

public sealed class GeminiDecisionClient : IDecisionClient
{
	public const string Model = "gemini-decision-2";
	private const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/decisions";
	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

	private readonly ModelCatalogue _catalogue;
	private readonly HttpClient _http;

	public GeminiDecisionClient(ModelCatalogue catalogue)
		: this(catalogue, new HttpClient { Timeout = TimeSpan.FromSeconds(15) }) { }

	internal GeminiDecisionClient(ModelCatalogue catalogue, HttpClient http)
	{
		_catalogue = catalogue;
		_http = http;
	}

	public bool IsConfigured => !string.IsNullOrWhiteSpace(CortanaEnvironment.Read("CORTANA_GEMINI_KEY"));

	public async Task<DecisionResult?> Decide(DecisionRequest request, CancellationToken token = default)
	{
		string? key = CortanaEnvironment.Read("CORTANA_GEMINI_KEY");
		if (string.IsNullOrWhiteSpace(key)) return null;
		if (string.IsNullOrWhiteSpace(request.Input) || request.Questions.Count == 0) return null;
		if (!_catalogue.Available(Model)) return null;

		var questions = new JsonObject();
		foreach ((string id, DecisionQuestion question) in request.Questions)
			questions[id] = Serialize(question);

		var body = new JsonObject
		{
			["model"] = Model,
			["input"] = request.Input,
			["questions"] = questions
		};

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(RequestTimeout);

		try
		{
			using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
			{
				Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
			};
			message.Headers.Add("x-goog-api-key", key);

			using HttpResponseMessage response = await _http.SendAsync(message, timeout.Token);
			string payload = await response.Content.ReadAsStringAsync(timeout.Token);

			if (!response.IsSuccessStatusCode)
			{
				var status = (int)response.StatusCode;
				if (status is 404 or 408 or 429 or 500 or 502 or 503 or 504)
				{
					var retry = response.Headers.RetryAfter;
					_catalogue.Penalise(Model, payload, retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow);
				}
				else
				{
					Log.Error("Ai", $"Decision model returned {status}: {Detail(payload)}");
				}
				return null;
			}

			return Parse(payload);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			Log.Error("Ai", $"Decision routing skipped: {ex.Message}");
			return null;
		}
	}

	private static JsonObject Serialize(DecisionQuestion question) => question switch
	{
		NoulDecisionQuestion noul => SerializeNoul(noul),
		ChoiceDecisionQuestion choice => SerializeChoice(choice),
		_ => throw new InvalidOperationException($"Unsupported decision question type '{question.GetType().Name}'")
	};

	private static JsonObject SerializeNoul(NoulDecisionQuestion question)
	{
		var node = new JsonObject
		{
			["type"] = "noul",
			["instructions"] = question.Instructions
		};

		if (!string.IsNullOrWhiteSpace(question.TrueDescription) || !string.IsNullOrWhiteSpace(question.FalseDescription))
		{
			var criteria = new JsonObject();
			if (!string.IsNullOrWhiteSpace(question.TrueDescription)) criteria["true_description"] = question.TrueDescription;
			if (!string.IsNullOrWhiteSpace(question.FalseDescription)) criteria["false_description"] = question.FalseDescription;
			node["criteria"] = criteria;
		}

		return node;
	}

	private static JsonObject SerializeChoice(ChoiceDecisionQuestion question)
	{
		var criteria = new JsonObject();
		foreach ((string option, string description) in question.Criteria)
			criteria[option] = description;

		return new JsonObject
		{
			["type"] = "choice",
			["instructions"] = question.Instructions,
			["criteria"] = criteria
		};
	}

	private static DecisionResult? Parse(string payload)
	{
		JsonNode? root = JsonNode.Parse(payload);
		if (root?["prompt_feedback"]?["block_reason"]?.GetValue<string>() is { Length: > 0 } blocked)
		{
			Log.Error("Ai", $"Decision model blocked input ({blocked})");
			return null;
		}

		if (root?["answers"] is not JsonObject answersNode)
		{
			Log.Error("Ai", $"Decision model returned unexpected payload: {Snippet(payload)}");
			return null;
		}

		var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
		foreach ((string key, JsonNode? value) in answersNode)
		{
			if (value is not JsonObject entry) continue;
			double confidence = entry["confidence"]?.GetValue<double>() ?? 0;

			if (entry["noul"] is { } noulNode)
			{
				double probability = noulNode.GetValue<double>();
				answers[key] = new DecisionAnswer(probability, confidence > 0 ? confidence : Math.Max(probability, 1 - probability));
			}
			else if (entry["choice"]?.GetValue<string>() is { Length: > 0 } choice)
			{
				answers[key] = new DecisionAnswer(confidence, confidence, choice);
			}
		}

		if (answers.Count == 0)
		{
			Log.Error("Ai", $"Decision model returned no parseable answers: {Snippet(payload)}");
			return null;
		}

		return new DecisionResult(answers);
	}

	private static string Snippet(string payload) =>
		payload.Length <= 240 ? payload : payload[..240] + "…";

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
