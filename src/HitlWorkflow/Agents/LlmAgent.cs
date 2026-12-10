using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace HitlWorkflow.Agents;

public sealed record LlmOptions(Uri BaseUrl, string ApiKey, string Model)
{
    /// <summary>
    /// Builds options from LLM_BASE_URL, LLM_API_KEY and LLM_MODEL. The lookup is passed in, so the
    /// caller decides where values come from and tests never touch the real environment.
    /// </summary>
    public static LlmOptions From(Func<string, string?> lookup)
    {
        var baseUrl = lookup("LLM_BASE_URL");
        var apiKey = lookup("LLM_API_KEY");
        var model = lookup("LLM_MODEL");
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("O modo --llm precisa de LLM_BASE_URL, LLM_API_KEY e LLM_MODEL (veja .env.example).");
        }

        return new LlmOptions(new Uri(baseUrl.TrimEnd('/') + "/"), apiKey, model);
    }
}

/// <summary>
/// Calls an OpenAI-compatible chat completions endpoint and expects a JSON object back.
/// The engine still validates the result against the step schema.
/// </summary>
public sealed class LlmAgent(HttpClient http, LlmOptions options) : IAgent
{
    public async Task<JsonObject> RunAsync(AgentContext context, CancellationToken ct)
    {
        var fields = string.Join(", ", context.Step.Output.Properties.Keys);
        var user = new StringBuilder();
        user.AppendLine("Entrada (JSON):");
        user.AppendLine(context.Input.ToJsonString());
        foreach (var comment in context.Comments)
        {
            user.AppendLine($"Pedido de ajuste do revisor humano: {comment}");
        }

        var request = new JsonObject
        {
            ["model"] = options.Model,
            ["temperature"] = 0,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = $"{context.Step.Prompt}\nResponda só com um objeto JSON com os campos: {fields}." },
                new JsonObject { ["role"] = "user", ["content"] = user.ToString() }),
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(options.BaseUrl, "chat/completions"))
        {
            Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

        using var response = await http.SendAsync(message, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"o provedor de LLM respondeu {(int)response.StatusCode}");
        }

        var content = JsonNode.Parse(body)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()
            ?? throw new InvalidOperationException("resposta do LLM sem conteúdo");

        return JsonNode.Parse(StripFences(content)) as JsonObject
            ?? throw new InvalidOperationException("o LLM não devolveu um objeto JSON");
    }

    private static string StripFences(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewLine = trimmed.IndexOf('\n');
        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewLine > 0 && lastFence > firstNewLine ? trimmed[(firstNewLine + 1)..lastFence] : trimmed;
    }
}
