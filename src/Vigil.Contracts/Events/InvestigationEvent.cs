namespace Vigil.Contracts.Events;

/// <summary>
/// One entry of an investigation's append-only event log, the source for the UI, replay and audit.
/// Writes are idempotent by <see cref="EventId"/> (deterministic: derived from workflow and step, or from activity and
/// attempt). <see cref="Payload"/> is JSON. Type names follow the AG-UI vocabulary where one exists.
/// </summary>
public sealed record InvestigationEvent(
    string EventId,
    string InvestigationId,
    string Type,
    string Actor,
    DateTimeOffset OccurredAt,
    string Payload,
    string? WorkflowId = null,
    string? TraceId = null);

/// <summary>
/// An event with its global, strictly increasing sequence number (the SSE <c>id</c>) and when the log stored it
/// (database clock; latency measurements).
/// </summary>
public sealed record StoredEvent(long Seq, InvestigationEvent Event, DateTimeOffset RecordedAt = default);

/// <summary>Event type names.</summary>
public static class EventTypes
{
    public const string InvestigationStarted = "INVESTIGATION_STARTED";
    public const string InvestigationCompleted = "INVESTIGATION_COMPLETED";

    /// <summary>An agent run starts in a workflow (AG-UI <c>RUN_STARTED</c>).</summary>
    public const string RunStarted = "RUN_STARTED";

    /// <summary>An agent run finished (AG-UI <c>RUN_FINISHED</c>).</summary>
    public const string RunFinished = "RUN_FINISHED";

    /// <summary>An agent delegated a task to another agent.</summary>
    public const string TaskRequested = "TASK_REQUESTED";

    /// <summary>A delegated task returned its findings.</summary>
    public const string TaskResult = "TASK_RESULT";

    /// <summary>A tool activity attempt started (AG-UI <c>TOOL_CALL_START</c>).</summary>
    public const string ToolCallStart = "TOOL_CALL_START";

    /// <summary>A tool activity completed, once per activity (AG-UI <c>TOOL_CALL_END</c>).</summary>
    public const string ToolCallEnd = "TOOL_CALL_END";

    /// <summary>A tool activity attempt failed.</summary>
    public const string ToolCallError = "TOOL_CALL_ERROR";

    /// <summary>One model call (agent, model, tokens, latency).</summary>
    public const string ModelCall = "MODEL_CALL";

    /// <summary>The context broker handed a context packet to an agent.</summary>
    public const string ContextTransferred = "CONTEXT_TRANSFERRED";

    /// <summary>An artifact (evidence, findings) was stored.</summary>
    public const string ArtifactCreated = "ARTIFACT_CREATED";

    /// <summary>The manager proposed a response action; it waits for a human decision.</summary>
    public const string HumanApprovalRequired = "HUMAN_APPROVAL_REQUIRED";

    /// <summary>A proposed action failed the policy checks (provenance, evidence) and never reached a human.</summary>
    public const string ActionRefused = "ACTION_REFUSED";

    /// <summary>An approved action was carried out (simulated).</summary>
    public const string ActionExecuted = "ACTION_EXECUTED";

    /// <summary>The manager asked the analyst a question.</summary>
    public const string InformationRequest = "INFORMATION_REQUEST";

    /// <summary>A human task missed its response SLA.</summary>
    public const string Escalation = "ESCALATION";

    /// <summary>A human decided (action, answer, review): actor, reason, subject. The audit trail.</summary>
    public const string HumanDecision = "HUMAN_DECISION";

    /// <summary>The report awaits the analyst's review.</summary>
    public const string ReviewRequested = "REVIEW_REQUESTED";

    /// <summary>The analyst sent the report back; the agents continue.</summary>
    public const string InvestigationReopened = "INVESTIGATION_REOPENED";

    /// <summary>A question to the analyst expired unanswered; the manager continued without it.</summary>
    public const string InformationExpired = "INFORMATION_EXPIRED";

    /// <summary>The SOC Manager recorded that two findings contradict each other.</summary>
    public const string ConflictDetected = "CONFLICT_DETECTED";

    /// <summary>A recorded conflict was resolved, or marked unresolved because the evidence cannot decide.</summary>
    public const string ConflictResolved = "CONFLICT_RESOLVED";

    /// <summary>A human decision was written to persistent memory (an incident case, or a lesson the analyst taught).</summary>
    public const string MemoryRecorded = "MEMORY_RECORDED";

    /// <summary>A lead took a memory item out of use or put it back; logged on the investigation the item came from.</summary>
    public const string MemoryStatusChanged = "MEMORY_STATUS_CHANGED";

    /// <summary>
    /// An agent's context was built without memory because the lookup failed for good (outage after every retry, or input
    /// the embedding model refused); its packet says so. Recorded so the gap is visible, never silent.
    /// </summary>
    public const string MemoryUnavailable = "MEMORY_UNAVAILABLE";
}
