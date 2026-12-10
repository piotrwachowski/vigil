namespace Vigil.Contracts.Agents;

// Plain-record views of the investigation's domain state: the manager's get_investigation_state tool, the workflow
// query, the outcome, and the continue-as-new snapshot.

public sealed record TaskView(string Id, string Agent, string Description, string Status);

public sealed record FindingView(string Id, string Task, string Agent, string Statement, bool IsInference, double Confidence, IReadOnlyList<string> Evidence);

public sealed record ConflictView(string Id, string First, string Second, string Reason, string State, string? Resolution);

/// <summary>The investigation state.</summary>
/// <param name="Status"><c>Open</c>, <c>Reported</c> (awaiting review) or <c>Closed</c>.</param>
/// <param name="Disposition"><c>Accepted</c> or <c>Rejected</c> once the analyst closed it.</param>
/// <param name="Decisions">Every human decision with actor and reason (the audit).</param>
public sealed record InvestigationStateView(
    string Status,
    IReadOnlyList<TaskView> Tasks,
    IReadOnlyList<FindingView> Findings,
    IReadOnlyList<ConflictView> Conflicts,
    IReadOnlyList<string> OpenQuestions,
    long TokensLeft,
    int ModelCallsLeft,
    IReadOnlyList<string> MissingForReport,
    string? Disposition,
    IReadOnlyList<ProposedActionView> Actions,
    IReadOnlyList<InformationRequestView> InformationRequests,
    IReadOnlyList<HumanDecisionView> Decisions,
    IReadOnlyList<EscalationView> Escalations,
    IReadOnlyList<InvestigationReport> PreviousReports);

/// <summary>Evidence as recorded in the investigation (content and hash, so integrity is re-checked on restore).</summary>
public sealed record EvidenceSnapshot(string Id, string Source, DateTimeOffset CollectedAt, string Content, string Sha256);

/// <summary>Everything needed to rebuild the domain aggregate after continue-as-new.</summary>
public sealed record InvestigationSnapshot(
    InvestigationStateView State,
    IReadOnlyList<EvidenceSnapshot> Evidence,
    InvestigationReport? Report);

/// <summary>Input of the evidence lookup activity (grounding a specialist's findings).</summary>
public sealed record EvidenceRequest(string InvestigationId, IReadOnlyList<string> EvidenceIds);
