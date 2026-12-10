namespace Vigil.Contracts.Agents;

// The human in the loop: payloads of the investigation workflow's Updates (validated before anything is recorded), and
// what its queries and outcome show. Decisions carry the actor and a reason for the audit.

/// <summary>The response actions the SOC Manager may propose (tool names). All are simulated and need approval.</summary>
public static class ResponseActions
{
    public const string IsolateHost = "isolate_host";
    public const string DisableAccount = "disable_account";
    public const string BlockIp = "block_ip";

    public static IReadOnlyList<string> All { get; } = [IsolateHost, DisableAccount, BlockIp];
}

/// <summary>Wire values of <see cref="ActionDecision.Decision"/>.</summary>
public static class ActionDecisions
{
    public const string Approve = "approve";
    public const string Reject = "reject";
}

/// <summary>Wire values of <see cref="ReviewDecision.Verdict"/>.</summary>
public static class ReviewVerdicts
{
    /// <summary>The report stands; the investigation closes.</summary>
    public const string Accept = "accept";

    /// <summary>The analyst disagrees with the report; the investigation closes with that disposition.</summary>
    public const string Reject = "reject";

    /// <summary>The agents continue with the analyst's instructions and submit a new report.</summary>
    public const string RequestMore = "request_more";

    public static IReadOnlyList<string> All { get; } = [Accept, Reject, RequestMore];
}

public static class HumanTaskKinds
{
    public const string Approval = "approval";
    public const string Information = "information";
    public const string Review = "review";
}

/// <summary>Update <c>DecideAction</c>: approve or reject a proposed response action.</summary>
/// <param name="Decision"><c>approve</c> or <c>reject</c>.</param>
public sealed record ActionDecision(string ActionId, string Decision, string Actor, string Reason);

/// <summary>Update <c>SubmitReview</c>: the analyst's review of the report.</summary>
/// <param name="Verdict"><c>accept</c>, <c>reject</c> or <c>request_more</c>.</param>
/// <param name="Instructions">What to investigate further (required for <c>request_more</c>).</param>
/// <param name="Teach">The analyst's explicit opt-in to keep this correction as a lesson for the agents (persistent
/// memory). Only with <c>reject</c> or <c>request_more</c>.</param>
/// <param name="CorrectClassification">With <paramref name="Teach"/>: the verdict the analyst says is right
/// (<c>true_positive</c>, <c>false_positive</c> or <c>inconclusive</c>), if they name one.</param>
public sealed record ReviewDecision(
    string Verdict, string Actor, string Reason, string? Instructions = null, bool Teach = false, string? CorrectClassification = null);

/// <summary>Update <c>ProvideInformation</c>: the analyst answers a question the manager asked.</summary>
public sealed record InformationAnswer(string RequestId, string Answer, string Actor);

/// <summary>What an accepted human command recorded: the decision id (audit) and its effect.</summary>
public sealed record DecisionReceipt(string DecisionId, string Subject, string Outcome);

/// <summary>Returned by the <c>Open</c> Update (Update-with-Start): the investigation exists and is registered.</summary>
public sealed record InvestigationTicket(string InvestigationId, string Status);

/// <summary>Something waiting for a human: an approval, a question or the report's review.</summary>
/// <param name="Id">The subject id the decision names: <c>action-n</c>, <c>info-n</c> or <c>report-n</c>.</param>
/// <param name="DueAt">The response SLA; past it the task is escalated.</param>
public sealed record HumanTaskView(string Id, string Kind, string Summary, DateTimeOffset RequestedAt, DateTimeOffset DueAt, bool Escalated);

/// <summary>A proposed response action and where it stands (<c>Pending</c>, <c>Approved</c>, <c>Rejected</c>, <c>Executed</c>).</summary>
public sealed record ProposedActionView(
    string Id, string Kind, string Target, string Reason, IReadOnlyList<string> Evidence, string Status, DateTimeOffset ProposedAt);

/// <summary>A question for the analyst (<c>Pending</c>, <c>Answered</c>, <c>Unanswered</c>).</summary>
public sealed record InformationRequestView(string Id, string Question, string Status, DateTimeOffset RequestedAt, string? Answer);

/// <summary>One human decision, as audited: what, by whom, why and when.</summary>
public sealed record HumanDecisionView(
    string Id, string Kind, string Subject, string Decision, string Actor, string Reason, DateTimeOffset At, string? Detail);

public sealed record EscalationView(string Subject, DateTimeOffset At);
