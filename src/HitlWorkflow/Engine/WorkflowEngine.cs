using System.Text.Json.Nodes;
using HitlWorkflow.Agents;
using HitlWorkflow.Definition;
using HitlWorkflow.Events;

namespace HitlWorkflow.Engine;

/// <summary>Thrown when a human decision does not fit the current state (for example, approving a finished run).</summary>
public sealed class InvalidDecisionException(string message) : Exception(message);

/// <summary>
/// Runs a workflow one step at a time. Every change is an event in the store, so any new
/// process can rebuild the run and continue from where it stopped.
/// </summary>
public sealed class WorkflowEngine(SqliteEventStore store, AgentRegistry agents)
{
    public async Task<RunState> StartAsync(
        string workflowJson,
        IReadOnlyDictionary<string, string> parameters,
        string? runId = null,
        CancellationToken ct = default)
    {
        var definition = WorkflowLoader.Parse(workflowJson, agents.Names);
        var missing = definition.Parameters.Where(p => !parameters.ContainsKey(p)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDecisionException($"Faltam parâmetros: {string.Join(", ", missing)}.");
        }

        runId ??= $"run-{Guid.NewGuid():N}"[..12];
        var data = new JsonObject
        {
            ["workflowId"] = definition.Id,
            // The definition is stored in the log, so editing the file later never changes a run in progress.
            ["definition"] = workflowJson,
            ["parameters"] = new JsonObject(definition.Parameters.Select(p =>
                KeyValuePair.Create(p, (JsonNode?)JsonValue.Create(parameters[p])))),
        };

        await store.AppendAsync(runId, 0, [NewEvent.Of(EventTypes.RunStarted, data: data)], ct);
        return await ResumeAsync(runId, ct);
    }

    public Task<IReadOnlyList<string>> ListRunIdsAsync(CancellationToken ct = default) => store.ListRunIdsAsync(ct);

    /// <summary>Step ids in the order of the definition stored with the run.</summary>
    public IReadOnlyList<string> StepOrder(RunState state) =>
        WorkflowLoader.Parse(state.DefinitionJson, agents.Names).Steps.Select(s => s.Id).ToList();

    public async Task<RunState> GetStatusAsync(string runId, CancellationToken ct = default) =>
        RunState.Replay(runId, await store.LoadAsync(runId, ct));

    /// <summary>
    /// Continues a run until it finishes, fails or reaches a checkpoint. Steps already done are skipped,
    /// so calling this again (or after a restart) never repeats work.
    /// </summary>
    public async Task<RunState> ResumeAsync(string runId, CancellationToken ct = default)
    {
        var state = await GetStatusAsync(runId, ct);
        if (state.IsFinished || state.Status == RunStatus.WaitingApproval)
        {
            return state;
        }

        var definition = WorkflowLoader.Parse(state.DefinitionJson, agents.Names);
        foreach (var step in definition.Steps)
        {
            var stepState = state.Step(step.Id);
            if (stepState.Status == StepStatus.Approved || (stepState.IsDone && !step.RequiresApproval))
            {
                continue;
            }

            if (stepState.Status == StepStatus.Completed && step.RequiresApproval)
            {
                // Done but the approval request was not recorded (process stopped in between).
                return await AppendAndReplay(state, [NewEvent.Of(EventTypes.ApprovalRequested, step.Id)], ct);
            }

            state = await AppendAndReplay(state, [NewEvent.Of(EventTypes.StepStarted, step.Id)], ct);
            var outcome = await RunStepAsync(state, step, ct);
            if (outcome.Type == EventTypes.StepFailed)
            {
                // Stop and report. No automatic retry: a person decides what happens next.
                return await AppendAndReplay(state, [outcome], ct);
            }

            var events = new List<NewEvent> { outcome };
            if (step.RequiresApproval)
            {
                events.Add(NewEvent.Of(EventTypes.ApprovalRequested, step.Id));
            }

            state = await AppendAndReplay(state, events, ct);
            if (step.RequiresApproval)
            {
                return state;
            }
        }

        return await AppendAndReplay(state, [NewEvent.Of(EventTypes.RunCompleted)], ct);
    }

    public async Task<RunState> ApproveAsync(string runId, string? comment = null, CancellationToken ct = default)
    {
        var state = await RequireCheckpoint(runId, ct);
        await AppendAndReplay(state, [Decision(EventTypes.StepApproved, state.PendingStepId!, "comment", comment)], ct);
        return await ResumeAsync(runId, ct);
    }

    /// <summary>Discards the pending step's output and runs that step again with the comment.</summary>
    public async Task<RunState> AdjustAsync(string runId, string comment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(comment))
        {
            throw new InvalidDecisionException("O ajuste precisa de um comentário dizendo o que mudar.");
        }

        var state = await RequireCheckpoint(runId, ct);
        await AppendAndReplay(state, [Decision(EventTypes.AdjustmentRequested, state.PendingStepId!, "comment", comment)], ct);
        return await ResumeAsync(runId, ct);
    }

    public async Task<RunState> RejectAsync(string runId, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidDecisionException("A rejeição precisa de um motivo.");
        }

        var state = await RequireCheckpoint(runId, ct);
        return await AppendAndReplay(state, [Decision(EventTypes.StepRejected, state.PendingStepId!, "reason", reason)], ct);
    }

    private async Task<NewEvent> RunStepAsync(RunState state, StepDefinition step, CancellationToken ct)
    {
        JsonObject output;
        try
        {
            var input = BuildInput(state, step);
            var context = new AgentContext(state.RunId, step, input, state.Step(step.Id).Comments.ToList());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(step.Timeout);

            // WaitAsync also stops waiting for an agent that ignores its cancellation token.
            output = await agents.Resolve(step).RunAsync(context, timeout.Token).WaitAsync(step.Timeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The process is shutting down: record nothing, so the step runs again on resume.
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return Failed(step, $"tempo limite de {step.Timeout.TotalSeconds:0.###} s excedido");
        }
        catch (Exception ex)
        {
            return Failed(step, ex.Message);
        }

        var problems = step.Output.Validate(output);
        if (problems.Count > 0)
        {
            return Failed(step, "saída fora do esquema: " + string.Join("; ", problems));
        }

        return NewEvent.Of(EventTypes.StepCompleted, step.Id, new JsonObject { ["output"] = output });
    }

    private static JsonObject BuildInput(RunState state, StepDefinition step)
    {
        var input = new JsonObject();
        foreach (var (name, reference) in step.Input)
        {
            var parts = reference.Split('.');
            JsonNode? value = parts[0] == "params"
                ? state.Parameters[parts[1]]
                : parts.Length == 2
                    ? state.Step(parts[1]).Output
                    : state.Step(parts[1]).Output?[parts[2]];

            input[name] = value?.DeepClone()
                ?? throw new InvalidOperationException($"entrada '{name}' sem valor ({reference})");
        }

        return input;
    }

    private async Task<RunState> RequireCheckpoint(string runId, CancellationToken ct)
    {
        var state = await GetStatusAsync(runId, ct);
        return state.Status == RunStatus.WaitingApproval
            ? state
            : throw new InvalidDecisionException($"A execução '{runId}' não está esperando aprovação (situação: {state.Status.ToLabel()}).");
    }

    private async Task<RunState> AppendAndReplay(RunState state, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        await store.AppendAsync(state.RunId, state.Version, events, ct);
        return await GetStatusAsync(state.RunId, ct);
    }

    private static NewEvent Failed(StepDefinition step, string error) =>
        NewEvent.Of(EventTypes.StepFailed, step.Id, new JsonObject { ["error"] = error });

    private static NewEvent Decision(string type, string stepId, string key, string? text) =>
        NewEvent.Of(type, stepId, text is null ? [] : new JsonObject { [key] = text });
}
