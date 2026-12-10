using System.Text.Json.Nodes;
using HitlWorkflow.Definition;

namespace HitlWorkflow.Tests;

public sealed class WorkflowValidationTests
{
    private const string ValidStep = """
        { "id": "um", "agent": "pesquisador", "input": { "tema": "params.tema" },
          "output": { "required": ["a"], "properties": { "a": { "type": "string" } } },
          "requiresApproval": false, "timeoutSeconds": 5 }
        """;

    private static readonly IReadOnlySet<string> Agents = new HashSet<string> { "pesquisador", "redator" };

    [Fact]
    public void Example_workflow_is_valid()
    {
        var definition = WorkflowLoader.LoadFile(Sandbox.ExampleWorkflowPath,
            new HashSet<string> { "pesquisador", "redator", "revisor-tom", "publicador" });

        Assert.Equal(["pesquisar", "redigir", "revisar-tom", "publicar"], definition.Steps.Select(s => s.Id));
        Assert.Equal(["redigir", "revisar-tom"], definition.Steps.Where(s => s.RequiresApproval).Select(s => s.Id));
        Assert.Equal("rascunho", definition.Steps[^1].Output.Properties["status"].Const);
    }

    [Theory]
    [InlineData("{ \"id\": \"x\", \"steps\": [", "JSON malformado")]
    [InlineData("{ \"id\": \"x\", \"steps\": [] }", "pelo menos uma etapa")]
    [InlineData("{ \"id\": \"Com Espaço\", \"parameters\": [\"tema\"], \"steps\": [STEP] }", "letras minúsculas")]
    [InlineData("{ \"id\": \"x\", \"parameters\": [\"tema\"], \"steps\": [STEP, STEP] }", "'id' repetido")]
    public void Workflow_level_problems_are_reported(string json, string expected)
    {
        var ex = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Parse(json.Replace("STEP", ValidStep), Agents));
        Assert.Contains(ex.Errors, e => e.Contains(expected));
    }

    [Theory]
    [InlineData("agent", "\"robo\"", "agente desconhecido 'robo'")]
    [InlineData("timeoutSeconds", null, "'timeoutSeconds' é obrigatório")]
    [InlineData("timeoutSeconds", "9999", "'timeoutSeconds' é obrigatório")]
    [InlineData("requiresApproval", "\"sim\"", "'requiresApproval' deve ser true ou false")]
    [InlineData("requireApproval", "true", "campo desconhecido 'requireApproval'")]
    [InlineData("input", "{ \"t\": \"params.nada\" }", "parâmetro 'nada'")]
    [InlineData("input", "{ \"t\": \"steps.futura.x\" }", "etapa 'futura', que não existe antes")]
    [InlineData("input", "{ \"t\": \"qualquer.coisa\" }", "referência inválida")]
    [InlineData("output", null, "'output' é obrigatório")]
    [InlineData("output", "{ \"properties\": { \"a\": { \"type\": \"data\" } } }", "precisa de 'type'")]
    [InlineData("output", "{ \"required\": [\"b\"], \"properties\": { \"a\": { \"type\": \"string\" } } }", "não está em 'output.properties'")]
    [InlineData("output", "{ \"properties\": { \"a\": { \"type\": \"number\", \"const\": \"1\" } } }", "'const' só vale")]
    public void Step_level_problems_are_reported(string field, string? value, string expected)
    {
        var step = JsonNode.Parse(ValidStep)!.AsObject();
        step.Remove(field);
        if (value is not null)
        {
            step[field] = JsonNode.Parse(value);
        }

        var json = $$"""{ "id": "x", "parameters": ["tema"], "steps": [{{step.ToJsonString()}}] }""";
        var ex = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Parse(json, Agents));

        Assert.Contains(ex.Errors, e => e.Contains(expected));
    }

    [Fact]
    public void Reference_to_a_field_the_previous_step_does_not_declare_is_reported()
    {
        var second = ValidStep.Replace("\"um\"", "\"dois\"").Replace("params.tema", "steps.um.inexistente");
        var json = $$"""{ "id": "x", "parameters": ["tema"], "steps": [{{ValidStep}}, {{second}}] }""";

        var ex = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Parse(json, Agents));

        Assert.Contains(ex.Errors, e => e.Contains("campo 'inexistente'"));
    }

    [Fact]
    public void All_problems_are_collected_in_one_pass()
    {
        const string json = """{ "steps": [ { "id": "a", "agent": "robo" } ] }""";

        var ex = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Parse(json, Agents));

        Assert.True(ex.Errors.Count >= 4, string.Join(" | ", ex.Errors));
    }

    [Fact]
    public void Output_schema_checks_required_fields_types_and_constants()
    {
        var schema = new OutputSchema(["status"], new Dictionary<string, FieldSchema>
        {
            ["status"] = new("string", "rascunho"),
            ["itens"] = new("array", null),
        });

        Assert.Empty(schema.Validate(new JsonObject { ["status"] = "rascunho", ["itens"] = new JsonArray() }));
        Assert.Contains("campo obrigatório ausente: 'status'", schema.Validate([]));
        Assert.Contains("campo 'status' deveria valer 'rascunho'", schema.Validate(new JsonObject { ["status"] = "publicado" }));
        Assert.Contains("campo 'itens' deveria ser do tipo array", schema.Validate(new JsonObject { ["status"] = "rascunho", ["itens"] = "x" }));
    }
}
