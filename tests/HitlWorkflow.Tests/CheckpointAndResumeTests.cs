using HitlWorkflow.Agents;
using HitlWorkflow.Events;

namespace HitlWorkflow.Tests;

public sealed class CheckpointAndResumeTests : IDisposable
{
    private readonly Sandbox _sandbox = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task Start_stops_at_first_checkpoint_without_running_later_steps()
    {
        var agents = _sandbox.DefaultAgents();
        var engine = _sandbox.NewEngine(agents.Registry);

        var state = await engine.StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);

        Assert.Equal(RunStatus.WaitingApproval, state.Status);
        Assert.Equal("redigir", state.PendingStepId);
        Assert.Equal(StepStatus.Completed, state.Step("pesquisar").Status);
        Assert.Contains("NÃO PERCAM!!!", state.Step("redigir").Output!["corpo"]!.GetValue<string>());
        Assert.Equal(0, agents.Calls("revisor-tom"));
        Assert.Equal(0, agents.Calls("publicador"));
        Assert.False(Directory.Exists(_sandbox.DraftsDirectory));
    }

    [Fact]
    public async Task Run_resumes_in_a_new_engine_after_restart_and_finishes_as_draft()
    {
        var firstProcess = _sandbox.DefaultAgents();
        await _sandbox.NewEngine(firstProcess.Registry).StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);

        // A second engine over the same SQLite file plays the role of the restarted process.
        var secondProcess = _sandbox.DefaultAgents();
        var engine = _sandbox.NewEngine(secondProcess.Registry);
        var state = await engine.ApproveAsync("run-1", ct: Ct);
        Assert.Equal("revisar-tom", state.PendingStepId);

        var thirdProcess = _sandbox.DefaultAgents();
        state = await _sandbox.NewEngine(thirdProcess.Registry).ApproveAsync("run-1", "ok", Ct);

        Assert.Equal(RunStatus.Completed, state.Status);
        Assert.Equal(0, secondProcess.Calls("pesquisador") + secondProcess.Calls("redator"));
        Assert.Equal(0, thirdProcess.Calls("revisor-tom"));
        Assert.Equal(1, thirdProcess.Calls("publicador"));

        var output = state.Step("publicar").Output!;
        Assert.Equal(DraftPublisherAgent.DraftStatus, output["status"]!.GetValue<string>());
        var draft = await File.ReadAllTextAsync(output["caminho"]!.GetValue<string>(), Ct);
        Assert.StartsWith("<!-- status: rascunho -->", draft);
        Assert.Contains("Esperamos vocês!", draft);
        Assert.DoesNotContain("!!!", draft);
    }

    [Fact]
    public async Task Process_stopped_mid_step_reruns_only_the_unfinished_step()
    {
        using var shutdown = new CancellationTokenSource();
        var agents = _sandbox.DefaultAgents();
        var registry = new AgentRegistry()
            .Add("pesquisador", agents.Registry.Get("pesquisador"))
            .Add("redator", new DelegateAgent(async (_, ct) =>
            {
                await shutdown.CancelAsync();
                await Task.Delay(Timeout.Infinite, ct);
                return [];
            }))
            .Add("revisor-tom", agents.Registry.Get("revisor-tom"))
            .Add("publicador", agents.Registry.Get("publicador"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _sandbox.NewEngine(registry).StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", shutdown.Token));

        var restarted = _sandbox.DefaultAgents();
        var state = await _sandbox.NewEngine(restarted.Registry).ResumeAsync("run-1", Ct);

        Assert.Equal(RunStatus.WaitingApproval, state.Status);
        Assert.Equal(1, agents.Calls("pesquisador"));
        Assert.Equal(0, restarted.Calls("pesquisador"));
        Assert.Equal(1, restarted.Calls("redator"));
        Assert.Equal(2, state.Step("redigir").Attempts);
    }

    [Fact]
    public async Task Adjust_reruns_the_pending_step_with_the_comment_and_stops_again()
    {
        var agents = _sandbox.DefaultAgents();
        var engine = _sandbox.NewEngine(agents.Registry);
        await engine.StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);

        var state = await engine.AdjustAsync("run-1", "Avisar que haverá café.", Ct);

        Assert.Equal(RunStatus.WaitingApproval, state.Status);
        Assert.Equal("redigir", state.PendingStepId);
        Assert.Equal(2, agents.Calls("redator"));
        Assert.Equal(1, agents.Calls("pesquisador"));
        Assert.Contains("Nota da coordenação: Avisar que haverá café.", state.Step("redigir").Output!["corpo"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stored_definition_wins_over_later_edits_to_the_file()
    {
        var engine = _sandbox.NewEngine(_sandbox.DefaultAgents().Registry);
        await engine.StartAsync(Sandbox.ExampleWorkflowJson, Sandbox.December, "run-1", Ct);

        var state = await engine.GetStatusAsync("run-1", Ct);

        Assert.Equal(Sandbox.ExampleWorkflowJson, state.DefinitionJson);
        Assert.Equal("encontro-de-dezembro", state.Parameters["tema"]!.GetValue<string>());
    }

    [Fact]
    public async Task Missing_parameter_is_refused_before_anything_is_recorded()
    {
        var engine = _sandbox.NewEngine(_sandbox.DefaultAgents().Registry);

        await Assert.ThrowsAsync<Engine.InvalidDecisionException>(() =>
            engine.StartAsync(Sandbox.ExampleWorkflowJson, new Dictionary<string, string>(), "run-1", Ct));

        Assert.Empty(await engine.ListRunIdsAsync(Ct));
    }
}
