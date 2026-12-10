using System.Text.Json.Nodes;

namespace HitlWorkflow.Events;

public enum RunStatus { Running, WaitingApproval, Completed, Failed, Rejected }

public enum StepStatus { Pending, Running, AwaitingApproval, Completed, Approved, Failed, Rejected }

public sealed class StepState
{
    public StepStatus Status { get; internal set; } = StepStatus.Pending;
    public JsonObject? Output { get; internal set; }
    public int Attempts { get; internal set; }
    public string? Error { get; internal set; }
    public List<string> Comments { get; } = [];

    /// <summary>Done means the engine must never run this step again.</summary>
    public bool IsDone => Status is StepStatus.Completed or StepStatus.Approved;
}

/// <summary>Current state of a run, rebuilt by replaying its events in order.</summary>
public sealed class RunState
{
    public required string RunId { get; init; }
    public string WorkflowId { get; private set; } = "";
    public string DefinitionJson { get; private set; } = "";
    public JsonObject Parameters { get; private set; } = [];
    public RunStatus Status { get; private set; } = RunStatus.Running;
    public string? PendingStepId { get; private set; }
    public string? Error { get; private set; }
    public long Version { get; private set; }
    public Dictionary<string, StepState> Steps { get; } = [];

    public bool IsFinished => Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Rejected;

    public StepState Step(string stepId)
    {
        if (!Steps.TryGetValue(stepId, out var step))
        {
            step = new StepState();
            Steps[stepId] = step;
        }

        return step;
    }

    public static RunState Replay(string runId, IReadOnlyList<StoredEvent> events)
    {
        if (events.Count == 0 || events[0].Type != EventTypes.RunStarted)
        {
            throw new InvalidOperationException($"Execução '{runId}' não encontrada.");
        }

        var state = new RunState { RunId = runId };
        foreach (var e in events)
        {
            state.Apply(e);
        }

        return state;
    }

    private void Apply(StoredEvent e)
    {
        Version = e.Version;
        var step = e.StepId is null ? null : Step(e.StepId);

        switch (e.Type)
        {
            case EventTypes.RunStarted:
                WorkflowId = e.Data["workflowId"]!.GetValue<string>();
                DefinitionJson = e.Data["definition"]!.GetValue<string>();
                Parameters = e.Data["parameters"]!.AsObject();
                break;
            case EventTypes.StepStarted:
                step!.Status = StepStatus.Running;
                step.Attempts++;
                break;
            case EventTypes.StepCompleted:
                step!.Status = StepStatus.Completed;
                step.Output = e.Data["output"]!.AsObject();
                break;
            case EventTypes.ApprovalRequested:
                step!.Status = StepStatus.AwaitingApproval;
                Status = RunStatus.WaitingApproval;
                PendingStepId = e.StepId;
                break;
            case EventTypes.StepApproved:
                step!.Status = StepStatus.Approved;
                AddComment(step, e);
                Status = RunStatus.Running;
                PendingStepId = null;
                break;
            case EventTypes.AdjustmentRequested:
                // The output is discarded; the step runs again with the comment as extra input.
                step!.Status = StepStatus.Pending;
                step.Output = null;
                AddComment(step, e);
                Status = RunStatus.Running;
                PendingStepId = null;
                break;
            case EventTypes.StepRejected:
                step!.Status = StepStatus.Rejected;
                Status = RunStatus.Rejected;
                Error = e.Data["reason"]?.GetValue<string>();
                PendingStepId = null;
                break;
            case EventTypes.StepFailed:
                step!.Status = StepStatus.Failed;
                step.Error = e.Data["error"]?.GetValue<string>();
                Status = RunStatus.Failed;
                Error = step.Error;
                break;
            case EventTypes.RunCompleted:
                Status = RunStatus.Completed;
                break;
            default:
                throw new InvalidOperationException($"Evento desconhecido '{e.Type}' na versão {e.Version}.");
        }
    }

    private static void AddComment(StepState step, StoredEvent e)
    {
        if (e.Data["comment"]?.GetValue<string>() is { Length: > 0 } comment)
        {
            step.Comments.Add(comment);
        }
    }
}

public static class StatusLabels
{
    public static string ToLabel(this RunStatus status) => status switch
    {
        RunStatus.Running => "em andamento",
        RunStatus.WaitingApproval => "aguardando aprovação",
        RunStatus.Completed => "concluída",
        RunStatus.Failed => "falhou",
        RunStatus.Rejected => "rejeitada",
        _ => status.ToString(),
    };

    public static string ToLabel(this StepStatus status) => status switch
    {
        StepStatus.Pending => "pendente",
        StepStatus.Running => "em execução",
        StepStatus.AwaitingApproval => "aguardando aprovação",
        StepStatus.Completed => "concluída",
        StepStatus.Approved => "aprovada",
        StepStatus.Failed => "falhou",
        StepStatus.Rejected => "rejeitada",
        _ => status.ToString(),
    };
}
