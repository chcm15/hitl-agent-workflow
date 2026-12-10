using System.Text.Json.Nodes;

namespace HitlWorkflow.Definition;

/// <summary>A workflow loaded and validated from a JSON file.</summary>
public sealed record WorkflowDefinition(
    string Id,
    string Description,
    IReadOnlyList<string> Parameters,
    IReadOnlyList<StepDefinition> Steps);

/// <summary>One step: which agent runs, what it reads, what it must return and whether a human approves it.</summary>
public sealed record StepDefinition(
    string Id,
    string Agent,
    IReadOnlyDictionary<string, string> Input,
    OutputSchema Output,
    bool RequiresApproval,
    TimeSpan Timeout,
    string? Prompt);

/// <summary>A small subset of JSON Schema: required fields, field types and an optional constant.</summary>
public sealed record OutputSchema(
    IReadOnlyList<string> Required,
    IReadOnlyDictionary<string, FieldSchema> Properties)
{
    public static readonly IReadOnlySet<string> KnownTypes =
        new HashSet<string> { "string", "number", "boolean", "array", "object" };

    /// <summary>Returns the list of violations; empty means the output is valid.</summary>
    public IReadOnlyList<string> Validate(JsonObject output)
    {
        var errors = new List<string>();
        foreach (var name in Required)
        {
            if (output[name] is null)
            {
                errors.Add($"campo obrigatório ausente: '{name}'");
            }
        }

        foreach (var (name, field) in Properties)
        {
            if (output[name] is not { } value)
            {
                continue;
            }

            if (!field.Matches(value))
            {
                errors.Add($"campo '{name}' deveria ser do tipo {field.Type}");
            }
            else if (field.Const is not null && value.GetValue<string>() != field.Const)
            {
                errors.Add($"campo '{name}' deveria valer '{field.Const}'");
            }
        }

        return errors;
    }
}

public sealed record FieldSchema(string Type, string? Const)
{
    public bool Matches(JsonNode value) => Type switch
    {
        "string" => value is JsonValue v && v.TryGetValue<string>(out _),
        "number" => value is JsonValue v && v.TryGetValue<double>(out _),
        "boolean" => value is JsonValue v && v.TryGetValue<bool>(out _),
        "array" => value is JsonArray,
        "object" => value is JsonObject,
        _ => false,
    };
}
