using System.Text.Json.Nodes;
using HitlWorkflow.Events;

namespace HitlWorkflow.Tests;

public sealed class IdempotencyTests : IDisposable
{
    private readonly Sandbox _sandbox = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task Resume_while_waiting_does_not_run_anything()
    {
        var agents = _sandbox.DefaultAgents();
        var engine = _sandbox.NewEngine(agents.Registry);
        var started = await engine.StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);

        var again = await engine.ResumeAsync("run-1", Ct);
        again = await _sandbox.NewEngine(agents.Registry).ResumeAsync("run-1", Ct);

        Assert.Equal(started.Version, again.Version);
        Assert.Equal(1, agents.Calls("pesquisador"));
        Assert.Equal(1, agents.Calls("redator"));
    }

    [Fact]
    public async Task Resume_of_a_completed_run_runs_nothing_and_keeps_one_draft()
    {
        var agents = _sandbox.DefaultAgents();
        var engine = _sandbox.NewEngine(agents.Registry);
        await engine.StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);
        await engine.ApproveAsync("run-1", ct: Ct);
        var done = await engine.ApproveAsync("run-1", ct: Ct);

        var again = await _sandbox.NewEngine(agents.Registry).ResumeAsync("run-1", Ct);

        Assert.Equal(RunStatus.Completed, again.Status);
        Assert.Equal(done.Version, again.Version);
        Assert.Equal(1, agents.Calls("publicador"));
        Assert.Single(Directory.GetFiles(_sandbox.DraftsDirectory));
    }

    [Fact]
    public async Task Completed_step_without_approval_request_is_not_rerun()
    {
        // Simulates a crash between "step completed" and "approval requested".
        var store = new SqliteEventStore(_sandbox.DatabasePath);
        var data = new JsonObject
        {
            ["workflowId"] = "comunicado-associados",
            ["definition"] = Sandbox.ExampleWorkflowJson,
            ["parameters"] = new JsonObject { ["tema"] = "encontro-de-dezembro" },
        };
        await store.AppendAsync("run-1", 0,
        [
            NewEvent.Of(EventTypes.RunStarted, data: data),
            NewEvent.Of(EventTypes.StepStarted, "pesquisar"),
            NewEvent.Of(EventTypes.StepCompleted, "pesquisar", new JsonObject { ["output"] = new JsonObject { ["fatos"] = new JsonArray("fato"), ["fontes"] = new JsonArray("f") } }),
            NewEvent.Of(EventTypes.StepStarted, "redigir"),
            NewEvent.Of(EventTypes.StepCompleted, "redigir", new JsonObject { ["output"] = new JsonObject { ["titulo"] = "t", ["corpo"] = "c" } }),
        ], Ct);

        var agents = _sandbox.DefaultAgents();
        var state = await _sandbox.NewEngine(agents.Registry).ResumeAsync("run-1", Ct);

        Assert.Equal(RunStatus.WaitingApproval, state.Status);
        Assert.Equal("redigir", state.PendingStepId);
        Assert.Equal(0, agents.Calls("pesquisador") + agents.Calls("redator"));
    }

    [Fact]
    public async Task Append_with_stale_version_is_refused()
    {
        var store = new SqliteEventStore(_sandbox.DatabasePath);
        var data = new JsonObject { ["workflowId"] = "x", ["definition"] = "{}", ["parameters"] = new JsonObject() };
        await store.AppendAsync("run-1", 0, [NewEvent.Of(EventTypes.RunStarted, data: data)], Ct);

        await Assert.ThrowsAsync<ConcurrencyException>(() =>
            store.AppendAsync("run-1", 0, [NewEvent.Of(EventTypes.RunCompleted)], Ct));
        Assert.Single(await store.LoadAsync("run-1", Ct));
    }
}
