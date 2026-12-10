
namespace Vigil.Domain;

/// <summary>
/// The human in the loop: response actions the manager proposes and a human approves or rejects, questions the manager
/// asks the analyst, the analyst's review of the report, escalations of tasks that missed their SLA, and the audit of
/// every human decision (actor, reason, time). Each command has a side-effect-free <c>Check…</c> twin, so a caller can
/// validate a human command before anything is recorded.
/// </summary>
public sealed partial class Investigation
{
    private readonly List<Report> _previousReports = [];
    private readonly List<ProposedAction> _actions = [];
    private readonly List<InformationRequest> _informationRequests = [];
    private readonly List<HumanDecision> _decisions = [];
    private readonly List<Escalation> _escalations = [];

    /// <summary>Set when the analyst closes the investigation.</summary>
    public Disposition? Disposition { get; private set; }

    /// <summary>Reports the analyst sent back for more investigation, oldest first.</summary>
    public IReadOnlyList<Report> PreviousReports => _previousReports;

    public IReadOnlyList<ProposedAction> Actions => _actions;

    public IReadOnlyList<InformationRequest> InformationRequests => _informationRequests;

    /// <summary>Every human decision, in order (the audit).</summary>
    public IReadOnlyList<HumanDecision> Decisions => _decisions;

    public IReadOnlyList<Escalation> Escalations => _escalations;

    /// <summary>The subject id of the report under review (<c>report-n</c>, counting reports sent back).</summary>
    public string ReportSubject => $"report-{_previousReports.Count + 1}";

    /// <summary>
    /// Records a proposed response action, pending a human decision. Refused unless it cites evidence recorded in this
    /// investigation and at least one cited record names the target as a whole token (provenance: an action may only
    /// target an entity the evidence shows, never one that appears only in text the model produced).
    /// </summary>
    public DomainResult ProposeAction(string kind, string target, string reason, IReadOnlyList<EvidenceId> evidence, DateTimeOffset at)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        if (string.IsNullOrWhiteSpace(kind))
        {
            return new Rejected("A response action needs a kind.");
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return new Rejected($"A {kind} proposal needs a target.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return new Rejected($"Explain why {kind} {target} is needed.");
        }

        var cited = (evidence ?? []).Distinct().ToList();
        if (cited.Count == 0)
        {
            return new Rejected($"A {kind} proposal must cite the evidence it rests on (evidence ids the findings cite).");
        }

        var unknown = cited.Where(id => !_evidence.ContainsKey(id)).Select(id => id.Value).ToList();
        if (unknown.Count > 0)
        {
            return new Rejected($"A proposal must cite evidence recorded in this investigation; unknown: {string.Join(", ", unknown)}.");
        }

        var trimmed = target.Trim();
        if (ResponseActionTargets.Check(kind, trimmed) is { } invalid)
        {
            return new Rejected(invalid);
        }

        if (!cited.Any(id => ResponseActionTargets.Names(kind, _evidence[id].Content, trimmed)))
        {
            return new Rejected($"None of the cited evidence names '{trimmed}' as a {ResponseActionTargets.Entity(kind)}: a response action may only " +
                "target an entity a cited record shows in its entity fields, never one that appears only in free text.");
        }

        if (_actions.Exists(a => a.Status != ActionStatus.Rejected && a.Kind == kind && SameTarget(a.Target, trimmed)))
        {
            return new Rejected($"{kind} {trimmed} is already proposed.");
        }

        // A human said no: asking again with the same evidence only wears the approver down. A new proposal must cite
        // evidence none of the rejected ones cited.
        var rejectedBefore = _actions.Where(a => a.Status == ActionStatus.Rejected && a.Kind == kind && SameTarget(a.Target, trimmed)).ToList();
        if (rejectedBefore.Count > 0 && cited.All(id => rejectedBefore.Exists(a => a.Evidence.Contains(id))))
        {
            return new Rejected($"A human rejected {kind} {trimmed} ({string.Join(", ", rejectedBefore.Select(a => a.Id.Value))}). " +
                "Propose it again only with evidence the rejected proposal did not cite.");
        }

        var id = new ActionId($"action-{_actions.Count + 1}");
        _actions.Add(new ProposedAction(id, kind, trimmed, reason, cited, ActionStatus.Pending, at));
        return new Accepted($"Action {id} ({kind} {trimmed}) awaits a human decision.");
    }

    /// <summary>Whether a human may decide the action now (no change).</summary>
    public DomainResult CheckActionDecision(ActionId id, string actor, string reason)
    {
        if (Status == InvestigationStatus.Closed)
        {
            return new Rejected("The investigation is closed; it takes no more decisions.");
        }

        var action = _actions.Find(a => a.Id == id);
        if (action is null)
        {
            return new Rejected($"Unknown action '{id}'.");
        }

        if (action.Status != ActionStatus.Pending)
        {
            return new Rejected($"Action {id} is already decided ({action.Status}).");
        }

        return MissingActorOrReason(actor, reason) ?? (DomainResult)new Accepted($"Action {id} can be decided.");
    }

    /// <summary>A human approves or rejects a pending action; the decision is recorded with actor and reason.</summary>
    public DomainResult DecideAction(ActionId id, bool approve, string actor, string reason, DateTimeOffset at)
    {
        var check = CheckActionDecision(id, actor, reason);
        if (check is Rejected)
        {
            return check;
        }

        var index = _actions.FindIndex(a => a.Id == id);
        _actions[index] = _actions[index] with { Status = approve ? ActionStatus.Approved : ActionStatus.Rejected };
        var decision = Record(HumanDecisionKind.Action, id.Value, approve ? "approve" : "reject", actor, reason, at);
        return new Accepted($"{decision.Id}: action {id} {(approve ? "approved" : "rejected")} by {actor}.");
    }

    /// <summary>An approved action was carried out. Refused for any action without an approving decision.</summary>
    public DomainResult MarkActionExecuted(ActionId id)
    {
        if (Status == InvestigationStatus.Closed)
        {
            return new Rejected("The investigation is closed.");
        }

        var index = _actions.FindIndex(a => a.Id == id);
        if (index < 0 || _actions[index].Status != ActionStatus.Approved)
        {
            return new Rejected($"Action {id} is not approved; it cannot run.");
        }

        _actions[index] = _actions[index] with { Status = ActionStatus.Executed };
        return new Accepted($"Action {id} executed.");
    }

    /// <summary>The manager asks the analyst a question (<c>INFORMATION_REQUEST</c>).</summary>
    public DomainResult RequestInformation(string question, DateTimeOffset at)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        if (string.IsNullOrWhiteSpace(question))
        {
            return new Rejected("A question for the analyst needs text.");
        }

        var id = new InformationRequestId($"info-{_informationRequests.Count + 1}");
        _informationRequests.Add(new InformationRequest(id, question, InformationStatus.Pending, at));
        return new Accepted($"Question {id} awaits the analyst.");
    }

    public DomainResult CheckAnswer(InformationRequestId id, string answer, string actor)
    {
        if (Status == InvestigationStatus.Closed)
        {
            return new Rejected("The investigation is closed; it takes no more answers.");
        }

        var request = _informationRequests.Find(r => r.Id == id);
        if (request is null)
        {
            return new Rejected($"Unknown information request '{id}'.");
        }

        if (request.Status != InformationStatus.Pending)
        {
            return new Rejected($"Information request {id} is no longer open ({request.Status}).");
        }

        return MissingActorOrReason(actor, answer, "An answer needs text.") ?? (DomainResult)new Accepted($"Request {id} can be answered.");
    }

    /// <summary>The analyst answers a question; recorded as a decision whose reason is the answer.</summary>
    public DomainResult AnswerInformation(InformationRequestId id, string answer, string actor, DateTimeOffset at)
    {
        var check = CheckAnswer(id, answer, actor);
        if (check is Rejected)
        {
            return check;
        }

        var index = _informationRequests.FindIndex(r => r.Id == id);
        _informationRequests[index] = _informationRequests[index] with { Status = InformationStatus.Answered, Answer = answer };
        var decision = Record(HumanDecisionKind.Information, id.Value, "answered", actor, answer, at);
        return new Accepted($"{decision.Id}: {actor} answered {id}.");
    }

    /// <summary>No answer arrived in time; the agent continues without one.</summary>
    public DomainResult ExpireInformation(InformationRequestId id)
    {
        var index = _informationRequests.FindIndex(r => r.Id == id);
        if (index < 0 || _informationRequests[index].Status != InformationStatus.Pending)
        {
            return new Rejected($"Information request {id} is not pending.");
        }

        _informationRequests[index] = _informationRequests[index] with { Status = InformationStatus.Unanswered };
        return new Accepted($"Information request {id} expired unanswered.");
    }

    /// <summary>Whether the analyst may review the report now (no change).</summary>
    public DomainResult CheckReview(ReviewVerdict verdict, string actor, string reason, string? instructions)
    {
        if (Status != InvestigationStatus.Reported)
        {
            return new Rejected(Status == InvestigationStatus.Closed
                ? "The investigation is closed; it takes no more reviews."
                : "No report awaits review.");
        }

        if (!Enum.IsDefined(verdict))
        {
            return new Rejected($"Unknown review verdict '{verdict}'.");
        }

        if (verdict == ReviewVerdict.RequestMore && string.IsNullOrWhiteSpace(instructions))
        {
            return new Rejected("Say what more to investigate.");
        }

        if (!IsHumanText(instructions))
        {
            return new Rejected(HumanTextRule);
        }

        return MissingActorOrReason(actor, reason) ?? (DomainResult)new Accepted("The report can be reviewed.");
    }

    /// <summary>
    /// The analyst's review: accepting or rejecting the report closes the investigation; requesting more reopens it (the
    /// report is kept as a previous report and the agents continue). Recorded with actor and reason.
    /// </summary>
    public DomainResult Review(ReviewVerdict verdict, string actor, string reason, string? instructions, DateTimeOffset at)
    {
        var check = CheckReview(verdict, actor, reason, instructions);
        if (check is Rejected)
        {
            return check;
        }

        var subject = ReportSubject;
        var decision = Record(HumanDecisionKind.Review, subject, verdict switch
        {
            ReviewVerdict.Accept => "accept",
            ReviewVerdict.Reject => "reject",
            _ => "request_more",
        }, actor, reason, at, instructions);

        switch (verdict)
        {
            case ReviewVerdict.RequestMore:
                _previousReports.Add(Report!);
                Report = null;
                Status = InvestigationStatus.Open;
                return new Accepted($"{decision.Id}: {actor} requested more investigation of {subject}.");
            default:
                Status = InvestigationStatus.Closed;
                Disposition = verdict == ReviewVerdict.Accept ? Domain.Disposition.Accepted : Domain.Disposition.Rejected;
                return new Accepted($"{decision.Id}: {actor} {(verdict == ReviewVerdict.Accept ? "accepted" : "rejected")} {subject}; closed.");
        }
    }

    /// <summary>Records that a pending human task (action, question or report under review) missed its SLA. Once per task.</summary>
    public DomainResult Escalate(string subject, DateTimeOffset at)
    {
        var pending = _actions.Exists(a => a.Id.Value == subject && a.Status == ActionStatus.Pending)
            || _informationRequests.Exists(r => r.Id.Value == subject && r.Status == InformationStatus.Pending)
            || (Status == InvestigationStatus.Reported && subject == ReportSubject);
        if (!pending)
        {
            return new Rejected($"'{subject}' is not awaiting a human.");
        }

        if (_escalations.Exists(e => e.Subject == subject))
        {
            return new Rejected($"'{subject}' is already escalated.");
        }

        _escalations.Add(new Escalation(subject, at));
        return new Accepted($"'{subject}' escalated.");
    }

    private HumanDecision Record(
        HumanDecisionKind kind, string subject, string decision, string actor, string reason, DateTimeOffset at, string? detail = null)
    {
        var record = new HumanDecision(new DecisionId($"decision-{_decisions.Count + 1}"), kind, subject, decision, actor.Trim(), reason, at, detail);
        _decisions.Add(record);
        return record;
    }

    /// <summary>Longest actor name a decision may record (it reaches the audit, events, memory and prompts).</summary>
    public const int MaxActorLength = 256;

    private static Rejected? MissingActorOrReason(string actor, string reason, string missingReason = "A decision needs a reason.") =>
        string.IsNullOrWhiteSpace(actor) ? new Rejected("A decision needs the actor who made it.")
        : actor.Trim().Length > MaxActorLength || actor.Any(char.IsControl)
            ? new Rejected($"An actor has at most {MaxActorLength} characters and no control characters.")
        : string.IsNullOrWhiteSpace(reason) ? new Rejected(missingReason)
        : !IsHumanText(reason) ? new Rejected(HumanTextRule)
        : null;

    /// <summary>What a reason, an answer or instructions may not hold.</summary>
    public const string HumanTextRule = "A reason, answer or instructions may hold tabs and line breaks but no other control characters.";

    /// <summary>
    /// Whether a person's text (reason, answer, instructions) holds only characters an audit record can keep: no control
    /// characters but tab, line feed and carriage return, the ones XML 1.0 allows. A NUL is refused by PostgreSQL's text and
    /// jsonb types, so the decision would stand without its HUMAN_DECISION event. Null is allowed.
    /// </summary>
    public static bool IsHumanText(string? text) =>
        text is null || !text.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r'));

    private static bool SameTarget(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
