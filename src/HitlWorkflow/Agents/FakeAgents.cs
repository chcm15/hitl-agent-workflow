using System.Text.Json.Nodes;

namespace HitlWorkflow.Agents;

/// <summary>Looks up facts for a topic in a local JSON knowledge base. Fails when nothing matches.</summary>
public sealed class ResearchAgent(string knowledgeBasePath) : IAgent
{
    public async Task<JsonObject> RunAsync(AgentContext context, CancellationToken ct)
    {
        var topic = Text(context.Input, "tema");
        var json = await File.ReadAllTextAsync(knowledgeBasePath, ct);
        var facts = JsonNode.Parse(json)!["fatos"]!.AsArray()
            .Select(f => f!.AsObject())
            .Where(f => f["temas"]!.AsArray().Any(t => t!.GetValue<string>() == topic))
            .ToList();

        if (facts.Count == 0)
        {
            throw new InvalidOperationException($"nenhum fato na base local para o tema '{topic}'");
        }

        return new JsonObject
        {
            ["fatos"] = new JsonArray(facts.Select(f => (JsonNode?)JsonValue.Create(f["texto"]!.GetValue<string>())).ToArray()),
            ["fontes"] = new JsonArray(facts.Select(f => (JsonNode?)JsonValue.Create(f["id"]!.GetValue<string>())).ToArray()),
        };
    }

    internal static string Text(JsonObject input, string name) =>
        input[name]?.GetValue<string>() ?? throw new InvalidOperationException($"entrada '{name}' ausente");
}

/// <summary>Builds a draft from the facts. Its closing line is loud on purpose, so the tone review has work to do.</summary>
public sealed class WriterAgent : IAgent
{
    public Task<JsonObject> RunAsync(AgentContext context, CancellationToken ct)
    {
        var topic = ResearchAgent.Text(context.Input, "tema").Replace('-', ' ');
        var lines = new List<string> { "Olá, associados!", "", "Seguem as novidades do clube:", "" };
        lines.AddRange(context.Input["fatos"]!.AsArray().Select(f => $"- {f!.GetValue<string>()}"));
        lines.AddRange(["", "NÃO PERCAM!!! A presença de todos é obrigatória."]);
        foreach (var comment in context.Comments)
        {
            lines.AddRange(["", $"Nota da coordenação: {comment}"]);
        }

        lines.AddRange(["", "Coordenação do clube"]);

        return Task.FromResult(new JsonObject
        {
            ["titulo"] = $"Comunicado aos associados: {topic}",
            ["corpo"] = string.Join("\n", lines),
        });
    }
}

/// <summary>Applies a fixed list of tone rules and reports each change it made.</summary>
public sealed class ToneReviewAgent : IAgent
{
    private static readonly (string From, string To, string Why)[] Rules =
    [
        ("NÃO PERCAM!!!", "Esperamos vocês!", "troca de caixa alta e exclamações por convite"),
        ("é obrigatória", "faz diferença", "troca de tom impositivo por cordial"),
        ("!!!", "!", "reduz exclamações repetidas"),
    ];

    public Task<JsonObject> RunAsync(AgentContext context, CancellationToken ct)
    {
        var title = ResearchAgent.Text(context.Input, "titulo");
        var body = ResearchAgent.Text(context.Input, "corpo");
        var changes = new JsonArray();

        foreach (var (from, to, why) in Rules)
        {
            if (body.Contains(from, StringComparison.Ordinal))
            {
                body = body.Replace(from, to, StringComparison.Ordinal);
                changes.Add(why);
            }
        }

        foreach (var comment in context.Comments)
        {
            body += $"\n\nNota da revisão: {comment}";
            changes.Add($"inclui pedido do revisor: {comment}");
        }

        return Task.FromResult(new JsonObject
        {
            ["titulo"] = title,
            ["corpo"] = body,
            ["ajustes"] = changes,
        });
    }
}

/// <summary>
/// Saves the text as a draft file. There is no "publish" path at all: a person reads the draft
/// and sends it by other means. Same run, same file, so running it again overwrites instead of duplicating.
/// </summary>
public sealed class DraftPublisherAgent(string draftsDirectory) : IAgent
{
    public const string DraftStatus = "rascunho";

    public async Task<JsonObject> RunAsync(AgentContext context, CancellationToken ct)
    {
        var title = ResearchAgent.Text(context.Input, "titulo");
        var body = ResearchAgent.Text(context.Input, "corpo");

        Directory.CreateDirectory(draftsDirectory);
        var path = Path.Combine(draftsDirectory, $"{context.RunId}.md");
        var content = $"<!-- status: {DraftStatus} -->\n# {title}\n\n{body}\n";
        await File.WriteAllTextAsync(path, content, ct);

        return new JsonObject
        {
            ["status"] = DraftStatus,
            ["caminho"] = path,
        };
    }
}
