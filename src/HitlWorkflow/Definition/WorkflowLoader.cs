using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HitlWorkflow.Definition;

public sealed class WorkflowValidationException(IReadOnlyList<string> errors)
    : Exception("Arquivo de workflow inválido:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => "- " + e)))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>
/// Parses a workflow file and collects every problem it finds, so the author fixes the file in one pass.
/// </summary>
public static partial class WorkflowLoader
{
    public const double MaxTimeoutSeconds = 600;

    private static readonly HashSet<string> StepKeys =
        ["id", "agent", "input", "output", "requiresApproval", "timeoutSeconds", "prompt"];

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SlugPattern();

    public static WorkflowDefinition LoadFile(string path, IReadOnlySet<string> knownAgents) =>
        Parse(File.ReadAllText(path), knownAgents);

    public static WorkflowDefinition Parse(string json, IReadOnlySet<string> knownAgents)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })
                as JsonObject ?? throw new WorkflowValidationException(["a raiz do arquivo deve ser um objeto JSON"]);
        }
        catch (JsonException ex)
        {
            throw new WorkflowValidationException([$"JSON malformado: {ex.Message}"]);
        }

        var errors = new List<string>();

        var id = ReadString(root, "id", "workflow", errors, required: true) ?? "";
        if (id.Length > 0 && !SlugPattern().IsMatch(id))
        {
            errors.Add($"workflow: 'id' deve usar letras minúsculas, números e hífens (recebido '{id}')");
        }

        var description = ReadString(root, "description", "workflow", errors, required: false) ?? "";
        var parameters = ReadParameters(root, errors);

        var steps = new List<StepDefinition>();
        if (root["steps"] is not JsonArray stepNodes || stepNodes.Count == 0)
        {
            errors.Add("workflow: 'steps' deve ser uma lista com pelo menos uma etapa");
        }
        else
        {
            for (var i = 0; i < stepNodes.Count; i++)
            {
                if (stepNodes[i] is not JsonObject stepNode)
                {
                    errors.Add($"etapa #{i + 1}: deve ser um objeto");
                    continue;
                }

                var step = ReadStep(stepNode, i, parameters, steps, knownAgents, errors);
                if (step is not null)
                {
                    steps.Add(step);
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new WorkflowValidationException(errors);
        }

        return new WorkflowDefinition(id, description, parameters, steps);
    }

    private static List<string> ReadParameters(JsonObject root, List<string> errors)
    {
        var parameters = new List<string>();
        if (root["parameters"] is null)
        {
            return parameters;
        }

        if (root["parameters"] is not JsonArray array)
        {
            errors.Add("workflow: 'parameters' deve ser uma lista de nomes");
            return parameters;
        }

        foreach (var item in array)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var name) && SlugPattern().IsMatch(name))
            {
                parameters.Add(name);
            }
            else
            {
                errors.Add($"workflow: parâmetro inválido '{item?.ToJsonString()}'");
            }
        }

        return parameters;
    }

    private static StepDefinition? ReadStep(
        JsonObject node,
        int index,
        IReadOnlyList<string> parameters,
        IReadOnlyList<StepDefinition> previous,
        IReadOnlySet<string> knownAgents,
        List<string> errors)
    {
        var where = $"etapa #{index + 1}";
        var before = errors.Count;

        foreach (var (key, _) in node)
        {
            if (!StepKeys.Contains(key))
            {
                errors.Add($"{where}: campo desconhecido '{key}'");
            }
        }

        var id = ReadString(node, "id", where, errors, required: true);
        if (id is not null)
        {
            where = $"etapa '{id}'";
            if (!SlugPattern().IsMatch(id))
            {
                errors.Add($"{where}: 'id' deve usar letras minúsculas, números e hífens");
            }

            if (previous.Any(s => s.Id == id))
            {
                errors.Add($"{where}: 'id' repetido");
            }
        }

        var agent = ReadString(node, "agent", where, errors, required: true);
        if (agent is not null && !knownAgents.Contains(agent))
        {
            errors.Add($"{where}: agente desconhecido '{agent}' (disponíveis: {string.Join(", ", knownAgents.Order())})");
        }

        var input = ReadInput(node, where, parameters, previous, errors);
        var output = ReadOutputSchema(node, where, errors);

        var requiresApproval = false;
        if (node["requiresApproval"] is { } approvalNode)
        {
            if (approvalNode is JsonValue av && av.TryGetValue<bool>(out var flag))
            {
                requiresApproval = flag;
            }
            else
            {
                errors.Add($"{where}: 'requiresApproval' deve ser true ou false");
            }
        }

        var timeout = TimeSpan.Zero;
        if (node["timeoutSeconds"] is JsonValue tv && tv.TryGetValue<double>(out var seconds)
            && seconds > 0 && seconds <= MaxTimeoutSeconds)
        {
            timeout = TimeSpan.FromSeconds(seconds);
        }
        else
        {
            errors.Add($"{where}: 'timeoutSeconds' é obrigatório e deve ficar entre 0 e {MaxTimeoutSeconds}");
        }

        var prompt = ReadString(node, "prompt", where, errors, required: false);

        if (errors.Count > before || id is null || agent is null || output is null)
        {
            return null;
        }

        return new StepDefinition(id, agent, input, output, requiresApproval, timeout, prompt);
    }

    private static Dictionary<string, string> ReadInput(
        JsonObject node,
        string where,
        IReadOnlyList<string> parameters,
        IReadOnlyList<StepDefinition> previous,
        List<string> errors)
    {
        var input = new Dictionary<string, string>();
        if (node["input"] is null)
        {
            return input;
        }

        if (node["input"] is not JsonObject inputNode)
        {
            errors.Add($"{where}: 'input' deve ser um objeto nome -> referência");
            return input;
        }

        foreach (var (name, value) in inputNode)
        {
            if (value is not JsonValue v || !v.TryGetValue<string>(out var reference))
            {
                errors.Add($"{where}: entrada '{name}' deve ser um texto como 'params.x' ou 'steps.etapa.campo'");
                continue;
            }

            var problem = CheckReference(reference, parameters, previous);
            if (problem is not null)
            {
                errors.Add($"{where}: entrada '{name}' {problem}");
                continue;
            }

            input[name] = reference;
        }

        return input;
    }

    private static string? CheckReference(string reference, IReadOnlyList<string> parameters, IReadOnlyList<StepDefinition> previous)
    {
        var parts = reference.Split('.');
        switch (parts)
        {
            case ["params", var name]:
                return parameters.Contains(name) ? null : $"usa o parâmetro '{name}', que não foi declarado";
            case ["steps", var stepId, ..] when parts.Length <= 3:
                var source = previous.FirstOrDefault(s => s.Id == stepId);
                if (source is null)
                {
                    return $"usa a etapa '{stepId}', que não existe antes desta";
                }

                if (parts.Length == 3 && !source.Output.Properties.ContainsKey(parts[2]))
                {
                    return $"usa o campo '{parts[2]}', que a etapa '{stepId}' não declara na saída";
                }

                return null;
            default:
                return $"tem referência inválida '{reference}'";
        }
    }

    private static OutputSchema? ReadOutputSchema(JsonObject node, string where, List<string> errors)
    {
        if (node["output"] is not JsonObject outputNode)
        {
            errors.Add($"{where}: 'output' é obrigatório e deve descrever o esquema da saída");
            return null;
        }

        var properties = new Dictionary<string, FieldSchema>();
        if (outputNode["properties"] is not JsonObject props || props.Count == 0)
        {
            errors.Add($"{where}: 'output.properties' deve declarar pelo menos um campo");
        }
        else
        {
            foreach (var (name, value) in props)
            {
                var type = (value as JsonObject)?["type"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : null;
                if (type is null || !OutputSchema.KnownTypes.Contains(type))
                {
                    errors.Add($"{where}: campo de saída '{name}' precisa de 'type' entre {string.Join(", ", OutputSchema.KnownTypes)}");
                    continue;
                }

                string? constant = null;
                if (value!["const"] is { } constNode)
                {
                    if (type != "string" || constNode is not JsonValue cv || !cv.TryGetValue(out constant))
                    {
                        errors.Add($"{where}: 'const' só vale para campos do tipo string");
                    }
                }

                properties[name] = new FieldSchema(type, constant);
            }
        }

        var required = new List<string>();
        if (outputNode["required"] is JsonArray requiredNode)
        {
            foreach (var item in requiredNode)
            {
                var name = item is JsonValue rv && rv.TryGetValue<string>(out var n) ? n : null;
                if (name is null || !properties.ContainsKey(name))
                {
                    errors.Add($"{where}: campo obrigatório '{item?.ToJsonString()}' não está em 'output.properties'");
                    continue;
                }

                required.Add(name);
            }
        }
        else if (outputNode["required"] is not null)
        {
            errors.Add($"{where}: 'output.required' deve ser uma lista");
        }

        return new OutputSchema(required, properties);
    }

    private static string? ReadString(JsonObject node, string key, string where, List<string> errors, bool required)
    {
        var value = node[key];
        if (value is null)
        {
            if (required)
            {
                errors.Add($"{where}: '{key}' é obrigatório");
            }

            return null;
        }

        if (value is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        errors.Add($"{where}: '{key}' deve ser um texto não vazio");
        return null;
    }
}
