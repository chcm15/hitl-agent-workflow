using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HitlWorkflow.Agents;
using HitlWorkflow.Cli;
using HitlWorkflow.Definition;

namespace HitlWorkflow.Tests;

public sealed class LlmAgentTests
{
    private static readonly LlmOptions Options = new(new Uri("https://llm.example.com/v1/"), "chave-de-teste", "modelo-a");

    [Fact]
    public async Task Sends_prompt_model_and_comments_and_parses_fenced_json()
    {
        var handler = new StubHandler("```json\n{ \"titulo\": \"T\", \"corpo\": \"C\" }\n```");
        var agent = new LlmAgent(new HttpClient(handler), Options);

        var output = await agent.RunAsync(Context(["Mais curto."]), TestContext.Current.CancellationToken);

        Assert.Equal("T", output["titulo"]!.GetValue<string>());
        Assert.Equal("https://llm.example.com/v1/chat/completions", handler.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer chave-de-teste", handler.Request.Headers.Authorization!.ToString());
        var body = JsonNode.Parse(handler.Body!)!;
        Assert.Equal("modelo-a", body["model"]!.GetValue<string>());
        Assert.Contains("Redija.", body["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Contains("Mais curto.", body["messages"]![1]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Non_json_answer_is_an_error()
    {
        var agent = new LlmAgent(new HttpClient(new StubHandler("não sei")), Options);

        await Assert.ThrowsAnyAsync<Exception>(() => agent.RunAsync(Context([]), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Options_require_all_three_values()
    {
        var values = new Dictionary<string, string> { ["LLM_BASE_URL"] = "https://llm.example.com", ["LLM_MODEL"] = "modelo-a" };

        Assert.Throws<InvalidOperationException>(() => LlmOptions.From(values.GetValueOrDefault));
    }

    private static AgentContext Context(IReadOnlyList<string> comments)
    {
        var step = new StepDefinition("redigir", "redator", new Dictionary<string, string>(),
            new OutputSchema(["titulo"], new Dictionary<string, FieldSchema> { ["titulo"] = new("string", null), ["corpo"] = new("string", null) }),
            true, TimeSpan.FromSeconds(5), "Redija.");
        return new AgentContext("run-1", step, new JsonObject { ["tema"] = "x" }, comments);
    }

    private sealed class StubHandler(string content) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(ct);
            var answer = new JsonObject
            {
                ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = content } }),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }
}

public sealed class CliTests : IDisposable
{
    private readonly Sandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task Start_status_approve_and_reject_through_the_cli()
    {
        var (code, output) = await Run("start", Sandbox.ExampleWorkflowPath, "--param", "tema=encontro-de-dezembro", "--run-id", "cli-1");
        Assert.Equal(CliApp.Ok, code);
        Assert.Contains("aguardando aprovação", output);
        Assert.Contains("[corpo]", output);

        (code, output) = await Run("approve", "cli-1");
        Assert.Contains("revisar-tom: aguardando aprovação", output);

        (code, output) = await Run("approve", "cli-1", "--comment", "pode seguir");
        Assert.Equal(CliApp.Ok, code);
        Assert.Contains("concluída", output);
        Assert.Single(Directory.GetFiles(_sandbox.DraftsDirectory));

        await Run("start", Sandbox.ExampleWorkflowPath, "--param", "tema=anuidade", "--run-id", "cli-2");
        (code, output) = await Run("reject", "cli-2", "--reason", "Valor ainda não confirmado.");
        Assert.Equal(CliApp.RunStopped, code);
        Assert.Contains("rejeitada", output);

        (code, output) = await Run("status");
        Assert.Contains("cli-1", output);
        Assert.Contains("cli-2", output);
    }

    [Fact]
    public async Task Usage_errors_return_exit_code_2()
    {
        Assert.Equal(CliApp.UsageError, (await Run()).Code);
        Assert.Equal(CliApp.UsageError, (await Run("approve")).Code);
        Assert.Equal(CliApp.UsageError, (await Run("approve", "nao-existe")).Code);
        Assert.Equal(CliApp.UsageError, (await Run("start", Sandbox.ExampleWorkflowPath, "--param", "sem-igual")).Code);
        Assert.Equal(CliApp.Ok, (await Run("validate", Sandbox.ExampleWorkflowPath)).Code);
    }

    private async Task<(int Code, string Output)> Run(params string[] args)
    {
        var all = args.Concat(["--db", _sandbox.DatabasePath, "--kb", Sandbox.KnowledgeBasePath, "--drafts", _sandbox.DraftsDirectory]).ToArray();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await new CliApp(stdout, stderr).RunAsync(all, TestContext.Current.CancellationToken);
        return (code, stdout.ToString() + stderr);
    }
}
