namespace Vigil.Contracts.Projections;

// Read models of one investigation, built only from its event log by InvestigationProjector (a pure reducer). The API
// serves them; the UI folds the same events the same way. Statuses and kinds are lower-case wire strings.

public static class InvestigationStatuses
{
    public const string Running = "running";
    public const string AwaitingApproval = "awaiting_approval";
    public const string AwaitingAnswer = "awaiting_answer";
    public const string AwaitingReview = "awaiting_review";

    /// <summary>The analyst accepted or rejected the report.</summary>
    public const string Closed = "closed";

    /// <summary>Finished without a review (no report, or review not required).</summary>
    public const string Completed = "completed";
}

/// <summary>The workspace read model: everything the Incident Workspace shows.</summary>
/// <param name="LastSeq">The last event folded in (resume point).</param>
public sealed record InvestigationProjection(
    string Id,
    string? Scenario,
    string? Alert,
    string Status,
    DateTimeOffset? StartedAt,
    DateTimeOffset? UpdatedAt,
    long LastSeq,
    int EventCount,
    ProjectedReport? Report,
    IReadOnlyList<ProjectedReport> PreviousReports,
    string? Disposition,
    IReadOnlyList<ProjectedHumanTask> Pending,
    IReadOnlyList<ProjectedAction> Actions,
    IReadOnlyList<ProjectedDecision> Decisions,
    ProjectedCounters Counters,
    ExecutionGraph Graph,
    IReadOnlyList<TimelineEntry> Timeline,
    IReadOnlyList<ProjectedConflict> Conflicts)
{
    public static InvestigationProjection Empty(string id) => new(
        id, null, null, InvestigationStatuses.Running, null, null, 0, 0, null, [], null, [], [], [], new ProjectedCounters(0, 0, 0, 0, 0),
        new ExecutionGraph([], []), [], []);

    /// <summary>The dashboard row.</summary>
    public InvestigationSummary Summary() => new(
        Id,
        Scenario,
        Alert,
        Status,
        StartedAt,
        UpdatedAt,
        Report?.Classification,
        Report?.Confidence,
        Disposition,
        Pending.Count(t => t.Kind == "approval"),
        Pending.Count(t => t.Kind == "information"),
        Pending.Any(t => t.Kind == "review"),
        Pending.Count(t => t.Escalated),
        Counters.Delegations,
        LastSeq);
}

/// <summary>A dashboard row.</summary>
public sealed record InvestigationSummary(
    string Id,
    string? Scenario,
    string? Alert,
    string Status,
    DateTimeOffset? StartedAt,
    DateTimeOffset? UpdatedAt,
    string? Classification,
    double? Confidence,
    string? Disposition,
    int PendingApprovals,
    int PendingQuestions,
    bool AwaitingReview,
    int Escalated,
    int Delegations,
    long LastSeq);

/// <summary>A report as submitted for review (<c>report-n</c>).</summary>
public sealed record ProjectedReport(string Subject, string? Classification, double? Confidence, string? Summary);

/// <summary>Something waiting for a human (<c>approval</c>, <c>information</c> or <c>review</c>).</summary>
public sealed record ProjectedHumanTask(string Id, string Kind, string Summary, DateTimeOffset RequestedAt, DateTimeOffset? DueAt, bool Escalated);

/// <summary>A proposed response action: <c>pending</c>, <c>approved</c>, <c>rejected</c>, <c>executed</c> or <c>refused</c> (by policy).</summary>
public sealed record ProjectedAction(
    string Id, string Kind, string Target, string? Reason, IReadOnlyList<string> Evidence, string Status, string? DecisionId, string? Refusal);

/// <summary>A human decision as audited.</summary>
public sealed record ProjectedDecision(
    string Id, string Kind, string Subject, string Decision, string Actor, string Reason, string? Detail, DateTimeOffset At);

/// <summary>Two findings the SOC Manager found contradictory: <c>open</c>, <c>resolved</c> or <c>unresolved</c>.</summary>
public sealed record ProjectedConflict(
    string Id, string First, string? FirstAgent, string Second, string? SecondAgent, string Reason, string State, string? Resolution);

public sealed record ProjectedCounters(int ModelCalls, int ToolCalls, long Tokens, int Delegations, int Results);

/// <summary>One line of the investigation timeline (key events only).</summary>
public sealed record TimelineEntry(long Seq, DateTimeOffset At, string Type, string Actor, string Summary);

/// <summary>The agent tree as it ran: the manager, specialists (child workflows) and sub-agents (in their caller's workflow).</summary>
public sealed record ExecutionGraph(IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges);

/// <param name="Kind"><c>manager</c>, <c>specialist</c> (own workflow) or <c>subagent</c> (in its caller's workflow).</param>
/// <param name="State"><c>requested</c>, <c>running</c> or <c>completed</c>.</param>
/// <param name="RequestedAt">When the task was handed over (the investigation's start for the manager).</param>
/// <param name="StartedAt">When the agent first ran.</param>
/// <param name="FinishedAt">When the agent first completed.</param>
public sealed record GraphNode(
    string Id, string Agent, string Kind, string WorkflowId, string? ParentId, string State, string? Task, int ModelCalls, int ToolCalls, long Tokens,
    DateTimeOffset? RequestedAt = null, DateTimeOffset? StartedAt = null, DateTimeOffset? FinishedAt = null);

/// <summary>A delegation from one agent to another.</summary>
public sealed record GraphEdge(string Id, string From, string To, string CallerWorkflowId, string? TaskId, string Placement, string State);
