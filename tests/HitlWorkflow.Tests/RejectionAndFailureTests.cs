using System.Text.Json.Nodes;
using HitlWorkflow.Agents;
using HitlWorkflow.Engine;
using HitlWorkflow.Events;

namespace HitlWorkflow.Tests;

public sealed class RejectionAndFailureTests : IDisposable
{
    private const string TwoStepWorkflow = """
        {
          "id": "teste",
          "steps": [
            { "id": "primeira", "agent": "alvo", "output": { "required": ["texto"], "properties": { "texto": { "type": "string" } } }, "timeoutSeconds": 0.2 },
            { "id": "segunda", "agent": "depois", "output": { "properties": { "texto": { "type": "string" } } }, "timeoutSeconds": 1 }
          ]
        }
        """;

    private readonly Sandbox _sandbox = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task Reject_ends_the_run_and_nothing_else_runs()
    {
        var agents = _sandbox.DefaultAgents();
        var engine = _sandbox.NewEngine(agents.Registry);
        await engine.StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);

        var state = await engine.RejectAsync("run-1", "Tom inadequado para o clube.", Ct);

        Assert.Equal(RunStatus.Rejected, state.Status);
        Assert.Equal(StepStatus.Rejected, state.Step("redigir").Status);
        Assert.Equal("Tom inadequado para o clube.", state.Error);

        state = await _sandbox.NewEngine(agents.Registry).ResumeAsync("run-1", Ct);
        Assert.Equal(RunStatus.Rejected, state.Status);
        Assert.Equal(0, agents.Calls("revisor-tom") + agents.Calls("publicador"));
        Assert.False(Directory.Exists(_sandbox.DraftsDirectory));
        await Assert.ThrowsAsync<InvalidDecisionException>(() => engine.ApproveAsync("run-1", ct: Ct));
    }

    [Fact]
    public async Task Decisions_need_a_waiting_run_and_a_text()
    {
        var engine = _sandbox.NewEngine(_sandbox.DefaultAgents().Registry);
        await engine.StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);

        await Assert.ThrowsAsync<InvalidDecisionException>(() => engine.RejectAsync("run-1", " ", Ct));
        await Assert.ThrowsAsync<InvalidDecisionException>(() => engine.AdjustAsync("run-1", "", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.ApproveAsync("nao-existe", ct: Ct));
    }

    [Fact]
    public async Task Failing_agent_stops_the_run_without_retrying()
    {
        var (engine, calls) = Build((_, _) => throw new InvalidOperationException("fonte indisponível"));

        var state = await engine.StartAsync(TwoStepWorkflow, new Dictionary<string, string>(), "run-1", Ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Equal("fonte indisponível", state.Error);
        Assert.Equal(StepStatus.Pending, state.Step("segunda").Status);

        // Resuming a failed run is a no-op: recovery is a human decision.
        state = await engine.ResumeAsync("run-1", Ct);
        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Equal(1, calls.Target);
        Assert.Equal(0, calls.After);
    }

    [Fact]
    public async Task Research_without_facts_fails_the_example_workflow()
    {
        var agents = _sandbox.DefaultAgents();
        var engine = _sandbox.NewEngine(agents.Registry);

        var state = await engine.StartAsync(Sandbox.ExampleWorkflowJson, new Dictionary<string, string> { ["tema"] = "tema-sem-fatos" }, "run-1", Ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Contains("nenhum fato", state.Error);
        Assert.Equal(0, agents.Calls("redator"));
    }

    [Fact]
    public async Task Step_that_exceeds_its_timeout_fails()
    {
        // This agent ignores the token on purpose; the engine must stop waiting anyway.
        var (engine, _) = Build(async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
            return new JsonObject { ["texto"] = "tarde demais" };
        });

        var state = await engine.StartAsync(TwoStepWorkflow, new Dictionary<string, string>(), "run-1", Ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Contains("tempo limite", state.Error);
    }

    [Fact]
    public async Task Output_outside_the_schema_fails_the_step()
    {
        var (engine, calls) = Build((_, _) => Task.FromResult(new JsonObject { ["texto"] = 42 }));

        var state = await engine.StartAsync(TwoStepWorkflow, new Dictionary<string, string>(), "run-1", Ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Contains("saída fora do esquema", state.Error);
        Assert.Contains("'texto'", state.Error);
        Assert.Equal(0, calls.After);
    }

    private (WorkflowEngine Engine, CallCounter Calls) Build(Func<AgentContext, CancellationToken, Task<JsonObject>> target)
    {
        var calls = new CallCounter();
        var registry = new AgentRegistry()
            .Add("alvo", new DelegateAgent((ctx, ct) =>
            {
                calls.Target++;
                return target(ctx, ct);
            }))
            .Add("depois", new DelegateAgent((_, _) =>
            {
                calls.After++;
                return Task.FromResult(new JsonObject { ["texto"] = "ok" });
            }));
        return (_sandbox.NewEngine(registry), calls);
    }

    private sealed class CallCounter
    {
        public int Target { get; set; }
        public int After { get; set; }
    }
}
