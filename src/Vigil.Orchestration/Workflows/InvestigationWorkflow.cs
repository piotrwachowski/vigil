using Microsoft.Extensions.AI;
using Temporalio.Exceptions;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Workflows;
using Vigil.Agents;
using Vigil.Contracts;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;
using Vigil.Domain;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Agents;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Investigations;
using Vigil.Orchestration.Memory;
using AgentResponse = Microsoft.Agents.AI.AgentResponse;
using AgentSession = Microsoft.Agents.AI.AgentSession;

namespace Vigil.Orchestration.Workflows;

/// <summary>
/// One investigation: hosts the SOC Manager <c>TemporalAgent</c>, the explicit investigation state
/// (<see cref="InvestigationRuntime"/>) and the human in the loop (<see cref="HumanLoop"/>). The manager decides on its
/// own whom to delegate to, what to ask the analyst, which containment to propose and when to report; this workflow runs
/// it in bounded rounds on one session, holds every proposed action until a human decides (<c>DecideAction</c>), then
/// waits for the analyst's review of the report (<c>SubmitReview</c>): accepting or rejecting closes the investigation,
/// requesting more starts another cycle of rounds on the same session. Human waits escalate at their SLA and hold no
/// worker. Between rounds it continues as new when the history grows (carrying session, state and counters).
/// </summary>
[Workflow]
public class InvestigationWorkflow
{
    public const string ManagerTask =
        "Investigate the alert above. Delegate to specialists as needed, weigh their findings, then submit the report.";

    /// <summary>Starts the message that sends a report back to the manager with the analyst's instructions.</summary>
    public const string AnalystReviewPrefix = "Analyst review";

    /// <summary>
    /// Consecutive manager responses whose every proposal policy refused (none reached a human) that one round tolerates;
    /// the next ends the round.
    /// </summary>
    public const int MaxRefusedProposalRounds = 3;

    /// <summary>Sent with the last tolerated round of refused proposals.</summary>
    public const string RefusedProposalsWarning =
        "Policy has refused every proposal of your last responses. Another response with only refused proposals ends this round: " +
        "propose only actions whose evidence names the target, or continue the investigation and submit the report.";

    /// <summary>Why the investigation stopped, in <c>INVESTIGATION_COMPLETED</c>.</summary>
    public static class StopReasons
    {
        public const string Report = "report";
        public const string Budget = "budget";
        public const string MaxRounds = "max_rounds";
    }

    private string _investigationId = string.Empty;
    private string _step = "starting";
    private bool _registered;
    private AgentRunContext? _context;
    private InvestigationRuntime? _runtime;
    private HumanLoop? _human;

    // Refusals of a round that ended at the refused-proposal cap or the budget, answered with the next run's input (the
    // plugin fails a run that leaves an approval request of the session unanswered).
    private IList<AIContent>? _held;
    private string? _stopReason;

    [WorkflowQuery]
    public AgentRunStatus GetStatus() =>
        new(AgentDefinitions.SocManager, _step, _context?.Delegations ?? 0, _context?.CompletedDelegations ?? 0);

    [WorkflowQuery]
    public InvestigationStateView? GetState() => _runtime?.View();

    /// <summary>What waits for a human now: approvals, questions and the report's review, with SLA and escalation.</summary>
    [WorkflowQuery]
    public IReadOnlyList<HumanTaskView> GetHumanTasks() => _human?.PendingTasks() ?? [];

    /// <summary>
    /// Update-with-Start target for idempotent creation: completes once the investigation is registered (so a caller
    /// can read it right away). Starting the same investigation id again attaches to the running workflow.
    /// </summary>
    [WorkflowUpdate]
    public async Task<InvestigationTicket> OpenAsync()
    {
        await Workflow.WaitConditionAsync(() => _registered);
        return new InvestigationTicket(_investigationId, _runtime?.Investigation.Status.ToString() ?? nameof(InvestigationStatus.Open));
    }

    [WorkflowUpdateValidator(nameof(DecideActionAsync))]
    public void ValidateDecideAction(ActionDecision decision) => Human.ValidateDecideAction(decision);

    /// <summary>A human approves or rejects a proposed response action.</summary>
    [WorkflowUpdate]
    public Task<DecisionReceipt> DecideActionAsync(ActionDecision decision) => Human.DecideActionAsync(decision);

    [WorkflowUpdateValidator(nameof(ProvideInformationAsync))]
    public void ValidateProvideInformation(InformationAnswer answer) => Human.ValidateProvideInformation(answer);

    /// <summary>The analyst answers a question the manager asked (<c>request_human_input</c>).</summary>
    [WorkflowUpdate]
    public Task<DecisionReceipt> ProvideInformationAsync(InformationAnswer answer) => Human.ProvideInformationAsync(answer);

    [WorkflowUpdateValidator(nameof(SubmitReviewAsync))]
    public void ValidateSubmitReview(ReviewDecision review) => Human.ValidateSubmitReview(review);

    /// <summary>The analyst reviews the report: accept, reject, or request more investigation.</summary>
    [WorkflowUpdate]
    public Task<DecisionReceipt> SubmitReviewAsync(ReviewDecision review) => Human.SubmitReviewAsync(review);

    [WorkflowRun]
    public async Task<InvestigationOutcome> RunAsync(InvestigationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _investigationId = request.InvestigationId;
        // Clamped here too, not only in the API: a Temporal client can start this workflow directly.
        var settings = InvestigationLimits.Clamp(request.Settings ?? new InvestigationSettings());
        var carry = request.Carry;
        _context = new AgentRunContext(request.InvestigationId, request.Scenario, new WorkflowEvents(request.InvestigationId))
        {
            MaxTasksPerAgent = settings.MaxTasksPerAgent,
        };
        var events = _context.Events;

        AgentSpecSet specs;
        if (carry is null)
        {
            _step = "registering";
            var record = new InvestigationRecord(request.InvestigationId, request.Scenario, request.Alert, Workflow.UtcNow, request.EffectiveMemoryScope);
            await Workflow.ExecuteLocalActivityAsync((InvestigationActivities a) => a.RegisterAsync(record), WorkflowDefaults.LocalWrites);
            await events.EmitAsync(EventTypes.InvestigationStarted, "vigil", new { scenario = request.Scenario, alert = request.Alert });

            _step = "resolving agent definitions";
            specs = await Workflow.ExecuteActivityAsync(
                (AgentCatalogActivities a) => a.ResolveAgents(AgentDefinitions.SocManager),
                WorkflowDefaults.ResolveAgents);
            _runtime = InvestigationRuntime.Start(request, settings);
        }
        else
        {
            // Carried-over state (agent specs, decisions, approvals) is trusted only from this workflow's own
            // continue-as-new, never from a start request. Temporal sets the continued run id
            // for continue-as-new, retries and cron runs alike; this workflow has neither a retry policy nor a cron
            // schedule, so a continued first attempt without one is a continue-as-new.
            if (Workflow.Info.ContinuedRunId is null || Workflow.Info.Attempt != 1 || !string.IsNullOrEmpty(Workflow.Info.CronSchedule))
            {
                throw new ApplicationFailureException(
                    "An investigation accepts carried-over state only from its own continue-as-new.", WorkflowNames.ForgedCarry, nonRetryable: true);
            }

            specs = carry.Specs;
            _runtime = InvestigationRuntime.Restore(request, settings, carry.State);
            _context.Restore(carry);
        }

        _registered = true;
        _runtime.Events = events;
        _context.Hooks = _runtime;
        _human = new HumanLoop(_runtime.Investigation, events, settings);
        var spec = specs.Get(AgentDefinitions.SocManager);
        var tools = _runtime.StateTools().Concat(_human.Tools()).ToDictionary(StringComparer.Ordinal);
        var manager = AgentFactory.Create(specs, AgentDefinitions.SocManager, _context, tools, settings.ManagerIterationsPerRound);
        var session = carry is null
            ? await manager.CreateSessionAsync()
            : await manager.DeserializeSessionAsync(carry.ManagerSession);

        string input;
        if (carry is null)
        {
            _step = "building context";
            var packet = await _context.BuildContextAsync(spec, "analyst", ManagerTask);
            events.Add(EventTypes.RunStarted, AgentDefinitions.SocManager, new
            {
                agent = AgentDefinitions.SocManager,
                instructionsVersion = spec.InstructionsVersion,
                contextPacket = packet.Id,
            });
            await events.FlushAsync();
            input = packet.Text;
        }
        else
        {
            input = NextRoundPrompt();
        }

        var lastText = string.Empty;
        var cycle = carry?.ReviewCycle ?? 1;
        var cycleFirstRound = carry?.CycleFirstRound ?? 1;
        var round = carry?.NextRound ?? 1;
        while (true)
        {
            for (; ; round++)
            {
                if (_runtime.BudgetExhausted)
                {
                    _stopReason = StopReasons.Budget;
                    break;
                }

                _step = $"investigating (round {round})";
                lastText = (await RunManagerAsync(manager, input, session)).Text;

                if (_runtime.Reported || round - cycleFirstRound + 1 >= settings.MaxRounds)
                {
                    break;
                }

                // Not while refusals are held: the next run answers them, and the carry holds no approval requests.
                if (_held is null && (Workflow.ContinueAsNewSuggested
                    || (settings.ContinueAsNewAfterEvents > 0 && Workflow.CurrentHistoryLength >= settings.ContinueAsNewAfterEvents)))
                {
                    _step = "continuing as new";
                    await events.FlushAsync();
                    var next = request with
                    {
                        Carry = new InvestigationCarry(
                            round + 1,
                            specs,
                            await manager.SerializeSessionAsync(session),
                            _runtime.Snapshot(),
                            _context.Findings,
                            _context.DelegationsPerAgent.ToDictionary(),
                            _context.ContextSequence,
                            (carry?.ContinuedAsNew ?? 0) + 1,
                            cycle,
                            cycleFirstRound),
                    };
                    // The next run starts on the deployment's current build. A run stays pinned to its build; an
                    // investigation moves to a new build only here, where its state is carried.
                    throw Workflow.CreateContinueAsNewException(
                        (InvestigationWorkflow wf) => wf.RunAsync(next),
                        new ContinueAsNewOptions { InitialVersioningBehavior = InitialVersioningBehavior.AutoUpgrade });
                }

                input = NextRoundPrompt();
            }

            if (!_runtime.Reported || !settings.RequireReview)
            {
                break;
            }

            _step = "awaiting review";
            var review = await _human.AwaitReviewAsync();
            await RememberAsync(request, review.Id.Value);
            if (_runtime.Investigation.Status != InvestigationStatus.Open)
            {
                break;
            }

            // The analyst sent the report back: another cycle of rounds on the same session, with their instructions.
            cycle++;
            round++;
            cycleFirstRound = round;
            input = $"{AnalystReviewPrefix} ({review.Actor}): more investigation requested before the report can be accepted. " +
                $"Instructions: {review.Detail} Reason: {review.Reason} " +
                "Follow the instructions (delegate what they ask for), then call submit_report with an updated report.";
        }

        _step = "completed";
        var report = _runtime.Report;
        var state = _runtime.View();
        events.Add(EventTypes.RunFinished, AgentDefinitions.SocManager, new { agent = AgentDefinitions.SocManager, summary = lastText });
        events.Add(EventTypes.InvestigationCompleted, "vigil", new
        {
            stopReason = report is not null ? StopReasons.Report : _stopReason ?? StopReasons.MaxRounds,
            classification = report?.Classification,
            confidence = report?.Confidence,
            disposition = state.Disposition,
            delegations = _context.Delegations,
            findings = _context.Findings.Count,
            actions = state.Actions.Select(a => new { a.Id, a.Kind, a.Target, a.Status }),
            decisions = state.Decisions.Count,
        });
        await events.FlushAsync();
        await Workflow.WaitConditionAsync(() => Workflow.AllHandlersFinished);
        return new InvestigationOutcome(request.InvestigationId, report?.Summary ?? lastText, _context.Findings, report, _runtime.View());
    }

    private HumanLoop Human => _human ?? throw new InvalidOperationException("The investigation is still starting; try again.");

    /// <summary>
    /// One manager run, then as many approval rounds as it needs: the plugin returns the approval requests of a response
    /// instead of running the tools, the human loop holds them until decided, and the manager continues with the
    /// responses (approved calls run, rejected ones come back with the human's reason). A continuation that carries a
    /// human's decision always runs, so an approved action is carried out; one with only policy refusals runs while the
    /// budget lasts and at most <see cref="MaxRefusedProposalRounds"/> times in a row, otherwise the round ends and its
    /// refusals go with the next run's input.
    /// </summary>
    private async Task<AgentResponse> RunManagerAsync(TemporalAgent manager, string input, AgentSession session)
    {
        AgentResponse response;
        if (_held is { } held)
        {
            _held = null;
            response = await manager.RunAsync(new ChatMessage(ChatRole.User, [.. held, new TextContent(input)]), session);
        }
        else
        {
            response = await manager.RunAsync(input, session);
        }

        Spend(response);
        var refusedInARow = 0;
        for (var requests = ApprovalRequests(response); requests.Count > 0; requests = ApprovalRequests(response))
        {
            var step = _step;
            _step = "awaiting approval";
            var decided = await _human!.DecideAsync(requests);
            _step = step;
            refusedInARow = decided.ReachedHuman ? 0 : refusedInARow + 1;
            if (!decided.ReachedHuman && (refusedInARow > MaxRefusedProposalRounds || _runtime!.BudgetExhausted))
            {
                _held = decided.Replies;
                break;
            }

            List<AIContent> replies = [.. decided.Replies];
            if (!decided.ReachedHuman && refusedInARow == MaxRefusedProposalRounds)
            {
                replies.Add(new TextContent(RefusedProposalsWarning));
            }

            response = await manager.RunAsync(new ChatMessage(ChatRole.User, replies), session);
            Spend(response);
        }

        return response;
    }

    /// <summary>
    /// Writes the analyst's decision to persistent memory: a lesson if they asked to teach it, and the incident
    /// case once they closed the investigation. Only human decisions write memory; a write that cannot succeed (a wrong
    /// configuration) is logged and the investigation goes on.
    /// </summary>
    private async Task RememberAsync(InvestigationRequest request, string decisionId)
    {
        var state = _runtime!.View();
        var decision = state.Decisions.Last(d => d.Id == decisionId);
        var scope = request.EffectiveMemoryScope;
        List<Contracts.Memory.MemoryWrite> writes = [];
        if (_human!.Teaching(decisionId) is { } lesson)
        {
            writes.Add(MemoryRecords.Lesson(scope, request.InvestigationId, request.Alert, decision, lesson.CorrectClassification));
        }

        if (_runtime.Investigation.Status == InvestigationStatus.Closed && _runtime.Report is { } report)
        {
            writes.Add(MemoryRecords.Case(scope, request.InvestigationId, request.Alert, state, report, decision));
        }

        foreach (var write in writes)
        {
            try
            {
                await Workflow.ExecuteActivityAsync((MemoryActivities a) => a.RecordAsync(write), WorkflowDefaults.RecordMemory);
            }
            catch (ActivityFailureException failure)
            {
                _context!.Events.Add(EventTypes.MemoryRecorded, "vigil", new
                {
                    memoryId = write.Id,
                    kind = write.Kind,
                    status = "failed",
                    decision = write.DecisionId,
                    error = failure.InnerException?.Message ?? failure.Message,
                });
                await _context.Events.FlushAsync();
            }
        }
    }

    private void Spend(AgentResponse response) =>
        _runtime!.Spend(response.Usage?.TotalTokenCount ?? 0, response.Messages.Count(m => m.Role == ChatRole.Assistant));

    private static List<ToolApprovalRequestContent> ApprovalRequests(AgentResponse response) =>
        [.. response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>()];

    private string NextRoundPrompt()
    {
        var state = _runtime!.View();
        var missing = state.MissingForReport.Count == 0 ? "nothing" : string.Join(", ", state.MissingForReport);
        var open = state.Conflicts.Count(c => c.State == "Open");
        return $"The report has not been submitted yet. Still missing for the report: {missing}. Open conflicts: {open}. " +
            "Continue: delegate what is missing or settle the conflicts, then call submit_report.";
    }
}
