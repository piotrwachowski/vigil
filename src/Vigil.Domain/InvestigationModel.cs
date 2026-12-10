namespace Vigil.Domain;

/// <summary>
/// <c>Open</c>: agents investigate. <c>Reported</c>: the report awaits the analyst's review (only human decisions and the
/// execution of approved actions change it). <c>Closed</c>: the analyst accepted or rejected the report; nothing changes.
/// </summary>
public enum InvestigationStatus
{
    Open,
    Reported,
    Closed,
}

/// <summary>How the analyst closed the investigation.</summary>
public enum Disposition
{
    Accepted,
    Rejected,
}

/// <summary>The analyst's review of a report: accept or reject it (closes), or request more investigation (reopens).</summary>
public enum ReviewVerdict
{
    Accept,
    Reject,
    RequestMore,
}

public enum ActionStatus
{
    /// <summary>Awaiting a human decision.</summary>
    Pending,
    Approved,
    Rejected,

    /// <summary>Approved and carried out (simulated).</summary>
    Executed,
}

public enum InformationStatus
{
    Pending,
    Answered,

    /// <summary>No answer arrived in time; the agent continued without one.</summary>
    Unanswered,
}

public enum HumanDecisionKind
{
    Action,
    Information,
    Review,
}

public enum TaskStatus
{
    Requested,
    Completed,
    Failed,
}

/// <summary>A unit of work delegated to an agent (created by the manager's delegation).</summary>
public sealed record InvestigationTask(TaskId Id, string Agent, string Description, TaskStatus Status);

/// <summary>A claim by an agent. Observations are facts; inferences carry a confidence. Every finding cites evidence.</summary>
public sealed record Finding(FindingId Id, TaskId Task, string Agent, string Statement, bool IsInference, double Confidence, IReadOnlyList<EvidenceId> Evidence);

/// <summary>What an agent reports for a task, before the investigation accepts it as findings.</summary>
public sealed record FindingDraft(string Statement, bool IsInference, double Confidence, IReadOnlyList<EvidenceId> Evidence);

public enum ConflictState
{
    Open,
    Resolved,
    MarkedUnresolved,
}

public sealed record Conflict(ConflictId Id, FindingId First, FindingId Second, string Reason, ConflictState State, string? Resolution);

/// <summary>The investigation report; <c>Confidence</c> is 0.0 to 1.0, <c>KeyEvidence</c> the evidence it rests on.</summary>
public sealed record Report(string Summary, string Classification, double Confidence = 0, IReadOnlyList<EvidenceId>? KeyEvidence = null);

/// <summary>
/// A consequential response action (isolate a host, disable an account, block an IP) the manager proposed. It never runs
/// without an approving human decision. <c>Kind</c> is the action's tool name; <c>Target</c> the host, account or IP.
/// </summary>
public sealed record ProposedAction(
    ActionId Id, string Kind, string Target, string Reason, IReadOnlyList<EvidenceId> Evidence, ActionStatus Status, DateTimeOffset ProposedAt);

/// <summary>A question the manager asked the analyst (<c>INFORMATION_REQUEST</c>) and, once given, the answer.</summary>
public sealed record InformationRequest(
    InformationRequestId Id, string Question, InformationStatus Status, DateTimeOffset RequestedAt, string? Answer = null);

/// <summary>
/// One human decision, for the audit: what was decided (<c>Kind</c>, <c>Subject</c> id, <c>Decision</c>), by whom and
/// why, and when (workflow time). <c>Detail</c> holds what the analyst asked for when requesting more investigation.
/// </summary>
public sealed record HumanDecision(
    DecisionId Id, HumanDecisionKind Kind, string Subject, string Decision, string Actor, string Reason, DateTimeOffset At, string? Detail = null);

/// <summary>A human task (approval, question, review) that missed its response SLA and was escalated.</summary>
public sealed record Escalation(string Subject, DateTimeOffset At);

/// <summary>Everything needed to rebuild an investigation (continue-as-new); see <see cref="Investigation.Restore"/>.</summary>
public sealed record InvestigationMemento(
    InvestigationStatus Status,
    Budget Budget,
    Report? Report,
    IReadOnlyList<Report> PreviousReports,
    Disposition? Disposition,
    IReadOnlyList<InvestigationTask> Tasks,
    IReadOnlyList<Evidence> Evidence,
    IReadOnlyList<Finding> Findings,
    IReadOnlyList<Conflict> Conflicts,
    IReadOnlyList<string> OpenQuestions,
    IReadOnlyList<ProposedAction> Actions,
    IReadOnlyList<InformationRequest> InformationRequests,
    IReadOnlyList<HumanDecision> Decisions,
    IReadOnlyList<Escalation> Escalations);

/// <summary>Limits a manager works within. Remaining amounts never go below zero.</summary>
public sealed record Budget(long Tokens, int ModelCalls)
{
    public bool CanAfford(long tokens, int modelCalls) => tokens <= Tokens && modelCalls <= ModelCalls;
}

/// <summary>Rules of one investigation, set when it starts.</summary>
/// <param name="Agents">Agents the manager may delegate to (its allowlist).</param>
/// <param name="MaxTasksPerAgent">Delegation cap per agent (stops runaway loops).</param>
/// <param name="RequiredForReport">Agents whose completed work must exist before a report is accepted.</param>
/// <param name="InitialBudget">Tokens and model calls the investigation may spend.</param>
public sealed record InvestigationPolicy(
    IReadOnlySet<string> Agents,
    int MaxTasksPerAgent,
    IReadOnlySet<string> RequiredForReport,
    Budget InitialBudget);
