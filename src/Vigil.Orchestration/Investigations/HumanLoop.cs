using Microsoft.Extensions.AI;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;
using Vigil.Agents;
using Vigil.Contracts;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Domain;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Tools;

namespace Vigil.Orchestration.Investigations;

/// <summary>
/// The human in the loop of one investigation workflow: the manager's approval-gated response actions, its questions to
/// the analyst, the analyst's review of the report, response SLAs with escalation, and the three Updates' validation and
/// effects. State lives in the domain aggregate (actions, questions, decisions, escalations), so it is carried across
/// continue-as-new with everything else. Every human decision is recorded with actor and reason and logged as
/// <c>HUMAN_DECISION</c>. Workflow code only; deterministic.
/// </summary>
public sealed class HumanLoop(Investigation investigation, WorkflowEvents events, InvestigationSettings settings)
{
    /// <summary>Carrying out an approved action (simulated, idempotent).</summary>
    public static ActivityOptions ExecuteActionOptions { get; } = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new RetryPolicy { MaximumAttempts = 5 },
    };

    private readonly HashSet<ActionId> _executing = [];
    private DateTimeOffset? _reviewRequestedAt;

    // Reviews with the analyst's "teach" opt-in, by decision id: the workflow writes them to memory as lessons.
    private readonly Dictionary<string, ReviewDecision> _teaching = new(StringComparer.Ordinal);

    /// <summary>The manager's human-loop tools by name: the question tool and the approval-gated response actions.</summary>
    public IReadOnlyDictionary<string, AIFunction> Tools()
    {
        var tools = new Dictionary<string, AIFunction>(StringComparer.Ordinal)
        {
            [ToolNames.RequestHumanInput] = new RequestHumanInputFunction(AskAsync),
        };
        foreach (var kind in ResponseActions.All)
        {
            tools[kind] = new ApprovalRequiredAIFunction(new ResponseActionFunction(kind, ExecuteApprovedAsync));
        }

        return tools;
    }

    /// <summary>What waits for a human now (query).</summary>
    public IReadOnlyList<HumanTaskView> PendingTasks()
    {
        var sla = settings.EffectiveHumanSla;
        bool Escalated(string subject) => investigation.Escalations.Any(e => e.Subject == subject);
        List<HumanTaskView> tasks =
        [
            .. investigation.Actions.Where(a => a.Status == ActionStatus.Pending).Select(a => new HumanTaskView(
                a.Id.Value, HumanTaskKinds.Approval, $"{a.Kind} {a.Target}: {a.Reason}", a.ProposedAt, a.ProposedAt + sla, Escalated(a.Id.Value))),
            .. investigation.InformationRequests.Where(r => r.Status == InformationStatus.Pending).Select(r => new HumanTaskView(
                r.Id.Value, HumanTaskKinds.Information, r.Question, r.RequestedAt, r.RequestedAt + sla, Escalated(r.Id.Value))),
        ];
        if (_reviewRequestedAt is { } requested && investigation.Status == InvestigationStatus.Reported)
        {
            var report = investigation.Report!;
            tasks.Add(new HumanTaskView(investigation.ReportSubject, HumanTaskKinds.Review,
                $"{report.Classification} ({report.Confidence:0.00}): {report.Summary}", requested, requested + sla, Escalated(investigation.ReportSubject)));
        }

        return tasks;
    }

    /// <summary>
    /// The approval requests of one manager response: each is checked against the policy (a known action kind, evidence
    /// recorded in the investigation that names the target); a proposal that fails is refused at once and never reaches
    /// a human. The rest wait for <c>DecideAction</c>, escalating at the SLA. Returns the responses for the manager's
    /// next run, in request order, and whether any proposal reached a human.
    /// </summary>
    public async Task<ApprovalRound> DecideAsync(IReadOnlyList<ToolApprovalRequestContent> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var decided = new List<(ToolApprovalRequestContent Request, ActionId? Action, string? Refusal)>();
        foreach (var request in requests)
        {
            var call = request.ToolCall as FunctionCallContent;
            if (call is null || !ResponseActions.All.Contains(call.Name))
            {
                decided.Add((request, null, $"'{(request.ToolCall as FunctionCallContent)?.Name}' is not a response action."));
                continue;
            }

            var proposal = ResponseActionFunction.Read(call.Name, call.Arguments);
            var result = investigation.ProposeAction(
                proposal.Kind, proposal.Target, proposal.Reason, [.. proposal.Evidence.Select(e => new EvidenceId(e))], Workflow.UtcNow);
            if (result is Rejected rejected)
            {
                decided.Add((request, null, rejected.Reason));
                events.Add(EventTypes.ActionRefused, AgentDefinitions.SocManager, new
                {
                    kind = proposal.Kind,
                    target = proposal.Target,
                    proposal.Reason,
                    proposal.Evidence,
                    refusal = rejected.Reason,
                });
                continue;
            }

            var action = investigation.Actions[^1];
            decided.Add((request, action.Id, null));
            events.Add(EventTypes.HumanApprovalRequired, AgentDefinitions.SocManager, new
            {
                actionId = action.Id.Value,
                action.Kind,
                action.Target,
                action.Reason,
                evidence = action.Evidence.Select(e => e.Value),
                dueAt = action.ProposedAt + settings.EffectiveHumanSla,
            });
        }

        await events.FlushAsync().ConfigureAwait(true);
        var pending = decided.Where(d => d.Action is not null).Select(d => d.Action!.Value).ToList();
        await WaitForHumansAsync(
            () => pending.All(id => Action(id).Status != ActionStatus.Pending),
            () => [.. pending.Where(id => Action(id).Status == ActionStatus.Pending).Select(id => id.Value)],
            giveUpAfter: null).ConfigureAwait(true);

        return new ApprovalRound([.. decided.Select(d =>
        {
            if (d.Action is not { } id)
            {
                return (AIContent)d.Request.CreateResponse(false, $"Refused by policy before reaching a human: {d.Refusal}");
            }

            var decision = investigation.Decisions.Last(x => x.Subject == id.Value);
            return Action(id).Status == ActionStatus.Approved
                ? d.Request.CreateResponse(true, $"{id} approved by {decision.Actor}: {decision.Reason}")
                : d.Request.CreateResponse(false, $"{id} rejected by {decision.Actor}: {decision.Reason}");
        })], pending.Count > 0);
    }

    /// <summary>
    /// Runs an approved action (called by <see cref="ResponseActionFunction"/> after the plugin passed the approval).
    /// Independently of the plugin, it runs only an action the investigation recorded as approved and not yet run.
    /// </summary>
    public async Task<object> ExecuteApprovedAsync(ActionCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var action = investigation.Actions.FirstOrDefault(a => a.Kind == call.Kind && a.Status == ActionStatus.Approved
            && string.Equals(a.Target, call.Target, StringComparison.OrdinalIgnoreCase) && !_executing.Contains(a.Id));
        if (action is null)
        {
            return new { status = "refused", kind = call.Kind, target = call.Target, reason = "No approved decision covers this action; nothing was done." };
        }

        _executing.Add(action.Id);
        var decision = investigation.Decisions.Last(d => d.Subject == action.Id.Value);
        var request = new ActionExecution(investigation.Id.Value, Workflow.Info.WorkflowId, action.Id.Value, action.Kind, action.Target,
            decision.Id.Value, decision.Actor, decision.Reason);
        var receipt = await Workflow.ExecuteActivityAsync(
            (ResponseActionActivities a) => a.ExecuteAsync(request), ExecuteActionOptions).ConfigureAwait(true);
        investigation.MarkActionExecuted(action.Id);
        return new
        {
            status = "executed",
            simulated = true,
            actionId = action.Id.Value,
            action.Kind,
            action.Target,
            approvedBy = decision.Actor,
            receipt.ExecutedAt,
        };
    }

    /// <summary>
    /// <c>request_human_input</c>: records the question, logs <c>INFORMATION_REQUEST</c> and waits for the answer
    /// (escalating at the SLA) or the timeout, after which the manager continues without one.
    /// </summary>
    public async Task<object> AskAsync(string question)
    {
        if (investigation.RequestInformation(question, Workflow.UtcNow) is Rejected rejected)
        {
            return new { status = "rejected", reason = rejected.Reason };
        }

        var request = investigation.InformationRequests[^1];
        var timeout = settings.EffectiveInformationTimeout;
        await events.EmitAsync(EventTypes.InformationRequest, AgentDefinitions.SocManager, new
        {
            requestId = request.Id.Value,
            question,
            dueAt = request.RequestedAt + settings.EffectiveHumanSla,
            expiresAt = request.RequestedAt + timeout,
        }).ConfigureAwait(true);

        var answered = await WaitForHumansAsync(
            () => Information(request.Id).Status != InformationStatus.Pending,
            () => Information(request.Id).Status == InformationStatus.Pending ? [request.Id.Value] : [],
            timeout).ConfigureAwait(true);

        if (!answered)
        {
            investigation.ExpireInformation(request.Id);
            await events.EmitAsync(EventTypes.InformationExpired, "vigil", new { requestId = request.Id.Value, timeout }).ConfigureAwait(true);
            return new
            {
                status = "unanswered",
                requestId = request.Id.Value,
                note = $"No answer within {timeout}. Continue with the evidence you have; record the question with add_open_question.",
            };
        }

        var decision = investigation.Decisions.Last(d => d.Subject == request.Id.Value);
        return new { status = "answered", requestId = request.Id.Value, answer = Information(request.Id).Answer, answeredBy = decision.Actor };
    }

    /// <summary>Logs <c>REVIEW_REQUESTED</c> and waits for <c>SubmitReview</c>, escalating at the SLA. Returns the verdict.</summary>
    public async Task<HumanDecision> AwaitReviewAsync()
    {
        var subject = investigation.ReportSubject;
        var report = investigation.Report!;
        _reviewRequestedAt = Workflow.UtcNow;
        await events.EmitAsync(EventTypes.ReviewRequested, "vigil", new
        {
            subject,
            report.Classification,
            report.Confidence,
            report.Summary,
            dueAt = _reviewRequestedAt + settings.EffectiveHumanSla,
        }).ConfigureAwait(true);

        await WaitForHumansAsync(
            () => investigation.Status != InvestigationStatus.Reported,
            () => investigation.Status == InvestigationStatus.Reported ? [subject] : [],
            giveUpAfter: null).ConfigureAwait(true);
        _reviewRequestedAt = null;
        return investigation.Decisions.Last(d => d.Subject == subject);
    }

    // Updates. Validators run before anything is recorded: a rejection leaves no trace in history or state. They judge
    // the state as the client sees it; ids reach a client only through events and queries emitted after the workflow
    // registered them, so a legitimate decision is never judged before its subject exists.

    public void ValidateDecideAction(ActionDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        Throw(decision.Decision is ActionDecisions.Approve or ActionDecisions.Reject
            ? investigation.CheckActionDecision(new ActionId(decision.ActionId ?? string.Empty), decision.Actor, decision.Reason)
            : new Rejected($"Decision must be '{ActionDecisions.Approve}' or '{ActionDecisions.Reject}'."));
    }

    public async Task<DecisionReceipt> DecideActionAsync(ActionDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var id = new ActionId(decision.ActionId);
        Throw(investigation.DecideAction(id, decision.Decision == ActionDecisions.Approve, decision.Actor, decision.Reason, Workflow.UtcNow));
        return await RecordAsync(investigation.Decisions[^1], $"{Action(id).Kind} {Action(id).Target}: {Action(id).Status}").ConfigureAwait(true);
    }

    public void ValidateProvideInformation(InformationAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        Throw(investigation.CheckAnswer(new InformationRequestId(answer.RequestId ?? string.Empty), answer.Answer, answer.Actor));
    }

    public async Task<DecisionReceipt> ProvideInformationAsync(InformationAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        Throw(investigation.AnswerInformation(new InformationRequestId(answer.RequestId), answer.Answer, answer.Actor, Workflow.UtcNow));
        return await RecordAsync(investigation.Decisions[^1], "answered").ConfigureAwait(true);
    }

    public void ValidateSubmitReview(ReviewDecision review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!settings.RequireReview)
        {
            Throw(new Rejected("This investigation runs without review."));
        }

        if (ParseVerdict(review.Verdict) is not { } verdict)
        {
            Throw(new Rejected($"Verdict must be one of: {string.Join(", ", ReviewVerdicts.All)}."));
            return;
        }

        if (verdict == ReviewVerdict.RequestMore && investigation.PreviousReports.Count + 1 >= settings.MaxReviewCycles)
        {
            Throw(new Rejected($"The report was already sent back {investigation.PreviousReports.Count} time(s); accept or reject it."));
        }

        if (review.Teach && verdict == ReviewVerdict.Accept)
        {
            Throw(new Rejected($"A lesson is taught with a correction: '{ReviewVerdicts.Reject}' or '{ReviewVerdicts.RequestMore}'."));
        }

        if (review.CorrectClassification is { } correct
            && (!review.Teach || !InvestigationRuntime.Classifications.Contains(correct)))
        {
            Throw(new Rejected(
                $"A correct classification is given only with a lesson (teach), as one of: {string.Join(", ", InvestigationRuntime.Classifications.Order(StringComparer.Ordinal))}."));
        }

        Throw(investigation.CheckReview(verdict, review.Actor, review.Reason, review.Instructions));
    }

    public async Task<DecisionReceipt> SubmitReviewAsync(ReviewDecision review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var subject = investigation.ReportSubject;
        Throw(investigation.Review(ParseVerdict(review.Verdict)!.Value, review.Actor, review.Reason, review.Instructions, Workflow.UtcNow));
        var decision = investigation.Decisions[^1];
        if (review.Teach)
        {
            _teaching[decision.Id.Value] = review;
        }

        if (investigation.Status == InvestigationStatus.Open)
        {
            events.Add(EventTypes.InvestigationReopened, decision.Actor, new { subject, instructions = review.Instructions });
        }

        return await RecordAsync(decision, investigation.Status == InvestigationStatus.Open
            ? "reopened"
            : $"closed ({investigation.Disposition})").ConfigureAwait(true);
    }

    /// <summary>The review behind <paramref name="decisionId"/> if the analyst asked to teach it as a lesson.</summary>
    public ReviewDecision? Teaching(string decisionId) => _teaching.GetValueOrDefault(decisionId);

    public static ReviewVerdict? ParseVerdict(string? verdict) => verdict switch
    {
        ReviewVerdicts.Accept => ReviewVerdict.Accept,
        ReviewVerdicts.Reject => ReviewVerdict.Reject,
        ReviewVerdicts.RequestMore => ReviewVerdict.RequestMore,
        _ => null,
    };

    /// <summary>
    /// Waits until <paramref name="done"/>; at the SLA escalates whatever is still pending (once each, <c>ESCALATION</c>)
    /// and keeps waiting, up to <paramref name="giveUpAfter"/> in total when given. No activity is open meanwhile.
    /// </summary>
    private async Task<bool> WaitForHumansAsync(Func<bool> done, Func<IReadOnlyList<string>> pending, TimeSpan? giveUpAfter)
    {
        var sla = settings.EffectiveHumanSla;
        var first = giveUpAfter is { } limit && limit < sla ? limit : sla;
        if (await Workflow.WaitConditionAsync(done, first).ConfigureAwait(true))
        {
            return true;
        }

        if (first < sla)
        {
            return false;
        }

        foreach (var subject in pending())
        {
            if (investigation.Escalate(subject, Workflow.UtcNow) is Accepted)
            {
                events.Add(EventTypes.Escalation, "vigil", new { subject, sla, escalateTo = "soc_lead" });
            }
        }

        await events.FlushAsync().ConfigureAwait(true);
        if (giveUpAfter is { } total)
        {
            return await Workflow.WaitConditionAsync(done, total - sla).ConfigureAwait(true);
        }

        await Workflow.WaitConditionAsync(done).ConfigureAwait(true);
        return true;
    }

    private async Task<DecisionReceipt> RecordAsync(HumanDecision decision, string outcome)
    {
        events.Add(EventTypes.HumanDecision, decision.Actor, new
        {
            decisionId = decision.Id.Value,
            kind = decision.Kind.ToString(),
            decision.Subject,
            decision.Decision,
            decision.Actor,
            decision.Reason,
            decision.Detail,
            outcome,
        });
        await events.FlushAsync().ConfigureAwait(true);
        return new DecisionReceipt(decision.Id.Value, decision.Subject, outcome);
    }

    private ProposedAction Action(ActionId id) => investigation.Actions.First(a => a.Id == id);

    private InformationRequest Information(InformationRequestId id) => investigation.InformationRequests.First(r => r.Id == id);

    /// <summary>A rejected human command fails the Update (in a validator: before anything is recorded).</summary>
    private static void Throw(DomainResult result)
    {
        if (result is Rejected rejected)
        {
            throw new ApplicationFailureException(rejected.Reason, errorType: WorkflowNames.InvalidHumanDecision, nonRetryable: true);
        }
    }
}

/// <summary>The responses to one manager response's approval requests, and whether any of them was decided by a human.</summary>
/// <param name="ReachedHuman">False when policy refused every proposal before a human saw it.</param>
public sealed record ApprovalRound(IList<AIContent> Replies, bool ReachedHuman);
