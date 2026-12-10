using System.Text.Json.Nodes;

namespace HitlWorkflow.Events;

/// <summary>Event names stored in the log. The log is the only source of truth for a run.</summary>
public static class EventTypes
{
    public const string RunStarted = "RunStarted";
    public const string StepStarted = "StepStarted";
    public const string StepCompleted = "StepCompleted";
    public const string StepFailed = "StepFailed";
    public const string ApprovalRequested = "ApprovalRequested";
    public const string StepApproved = "StepApproved";
    public const string AdjustmentRequested = "AdjustmentRequested";
    public const string StepRejected = "StepRejected";
    public const string RunCompleted = "RunCompleted";
}

/// <summary>An event to append. Data is a small JSON object.</summary>
public sealed record NewEvent(string Type, string? StepId, JsonObject Data)
{
    public static NewEvent Of(string type, string? stepId = null, JsonObject? data = null) =>
        new(type, stepId, data ?? []);
}

/// <summary>An event read back from the store, with its position in the run.</summary>
public sealed record StoredEvent(long Version, string Type, string? StepId, JsonObject Data, DateTimeOffset At);
