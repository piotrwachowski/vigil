using System.ComponentModel;
using Microsoft.Extensions.AI;
using Temporalio.Workflows;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Domain;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Agents;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Tools;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Investigations;

/// <summary>
/// The investigation's explicit state inside its workflow: the domain aggregate plus everything the manager needs around
/// it. It decides whether the manager's delegations may run (allowlist, cap, budget), records each as a task, grounds the
/// returned findings in recorded evidence, accounts token spend, and provides the manager's deterministic state tools.
/// Rejections reach the model as readable reasons. Workflow code only; deterministic.
/// </summary>
public sealed class InvestigationRuntime : IDelegationHooks
{
    // Stryker disable once all : a static initializer runs once per test host, so the MTP runner cannot test its mutants
    public static readonly IReadOnlySet<string> Classifications =
        new HashSet<string>(["true_positive", "false_positive", "inconclusive"], StringComparer.Ordinal);

    private InvestigationRuntime(Investigation investigation) => Investigation = investigation;

    public Investigation Investigation { get; }

    /// <summary>
    /// The workflow's event buffer: conflicts are recorded by in-workflow tools, so they are logged here. Events are only
    /// added (flushed with the next model call's events), so no workflow command is added.
    /// </summary>
    public WorkflowEvents? Events { get; set; }

    public static InvestigationPolicy Policy(InvestigationSettings settings) => new(
        new HashSet<string>(AgentDefinitions.All.Single(d => d.Name == AgentDefinitions.SocManager).Collaborators, StringComparer.Ordinal),
        settings.MaxTasksPerAgent,
        new HashSet<string>(AgentDefinitions.RequiredForReport, StringComparer.Ordinal),
        new Budget(settings.TokenBudget, settings.ModelCallBudget));

    public static InvestigationRuntime Start(InvestigationRequest request, InvestigationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(new Investigation(new InvestigationId(request.InvestigationId), request.Alert, Policy(settings)));
    }

    public static InvestigationRuntime Restore(InvestigationRequest request, InvestigationSettings settings, InvestigationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(snapshot);
        var state = snapshot.State;
        return new(Investigation.Restore(
            new InvestigationId(request.InvestigationId),
            request.Alert,
            Policy(settings),
            new InvestigationMemento(
                Enum.Parse<InvestigationStatus>(state.Status),
                new Budget(state.TokensLeft, state.ModelCallsLeft),
                snapshot.Report is { } report ? ToDomain(report) : null,
                [.. state.PreviousReports.Select(ToDomain)],
                state.Disposition is { } disposition ? Enum.Parse<Disposition>(disposition) : null,
                [.. state.Tasks.Select(t => new InvestigationTask(new TaskId(t.Id), t.Agent, t.Description, Enum.Parse<Domain.TaskStatus>(t.Status)))],
                [.. snapshot.Evidence.Select(e => new Evidence(new EvidenceId(e.Id), e.Source, e.CollectedAt, e.Content, e.Sha256))],
                [.. state.Findings.Select(f => new Finding(new FindingId(f.Id), new TaskId(f.Task), f.Agent, f.Statement, f.IsInference, f.Confidence,
                    [.. f.Evidence.Select(e => new EvidenceId(e))]))],
                [.. state.Conflicts.Select(c => new Conflict(new ConflictId(c.Id), new FindingId(c.First), new FindingId(c.Second), c.Reason,
                    Enum.Parse<ConflictState>(c.State), c.Resolution))],
                state.OpenQuestions,
                [.. state.Actions.Select(a => new ProposedAction(new ActionId(a.Id), a.Kind, a.Target, a.Reason,
                    [.. a.Evidence.Select(e => new EvidenceId(e))], Enum.Parse<ActionStatus>(a.Status), a.ProposedAt))],
                [.. state.InformationRequests.Select(r => new InformationRequest(new InformationRequestId(r.Id), r.Question,
                    Enum.Parse<InformationStatus>(r.Status), r.RequestedAt, r.Answer))],
                [.. state.Decisions.Select(d => new HumanDecision(new DecisionId(d.Id), Enum.Parse<HumanDecisionKind>(d.Kind), d.Subject, d.Decision,
                    d.Actor, d.Reason, d.At, d.Detail))],
                [.. state.Escalations.Select(e => new Escalation(e.Subject, e.At))])));
    }

    public bool Reported => Investigation.Status == InvestigationStatus.Reported;

    public InvestigationReport? Report => Investigation.Report is { } report ? ToContract(report) : null;

    /// <summary>No tokens or no model calls left: no new model work starts (delegations, manager runs).</summary>
    public bool BudgetExhausted => Investigation.Budget.Tokens <= 0 || Investigation.Budget.ModelCalls <= 0;

    public DelegationDecision BeforeDelegation(string agent, string task)
    {
        if (BudgetExhausted)
        {
            return DelegationDecision.Refuse(
                $"Budget exhausted ({Investigation.Budget.Tokens} tokens, {Investigation.Budget.ModelCalls} model calls left). Submit the report with what you have.");
        }

        return Investigation.RequestTask(agent, task) switch
        {
            Accepted => DelegationDecision.Allow(Investigation.Tasks[^1].Id.Value),
            Rejected rejected => DelegationDecision.Refuse(rejected.Reason),
        };
    }

    public async Task<object> AfterDelegationAsync(string agent, string taskId, SpecialistResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        Spend(result.Tokens, result.ModelCalls);

        var findings = result.Findings;
        var cited = findings.Observations.SelectMany(o => o.EvidenceRefs)
            .Concat(findings.Inferences.SelectMany(i => i.EvidenceRefs))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (cited.Count > 0)
        {
            var request = new EvidenceRequest(Investigation.Id.Value, cited);
            var recorded = await Workflow.ExecuteActivityAsync(
                (InvestigationActivities a) => a.ResolveEvidenceAsync(request), WorkflowDefaults.BuildContext).ConfigureAwait(true);
            foreach (var evidence in recorded)
            {
                Investigation.AddEvidence(new Evidence(new EvidenceId(evidence.Id), evidence.Source, evidence.CollectedAt, evidence.Content, evidence.Sha256));
            }
        }

        // Ground the findings: keep only evidence the investigation recorded; drop claims left with none.
        var known = Investigation.Evidence.Select(e => e.Id.Value).ToHashSet(StringComparer.Ordinal);
        List<FindingDraft> drafts =
        [
            .. findings.Observations.Select(o => new FindingDraft(o.Statement, false, 1.0, Grounded(o.EvidenceRefs, known))),
            .. findings.Inferences.Select(i => new FindingDraft(i.Statement, true, Math.Clamp(i.Confidence, 0, 1), Grounded(i.EvidenceRefs, known))),
        ];
        var grounded = drafts.Where(d => d.Evidence.Count > 0 && !string.IsNullOrWhiteSpace(d.Statement)).ToList();
        var dropped = drafts.Count - grounded.Count;
        var task = new TaskId(taskId);

        if (grounded.Count == 0)
        {
            Investigation.FailTask(task, "No finding cites evidence the investigation recorded.");
            return new
            {
                data = CollaboratorTool.AgentOutputNotice,
                status = "failed",
                taskId,
                agent,
                summary = findings.Summary,
                reason = "None of the findings cites recorded evidence (ev-... ids returned by tools); they were not accepted.",
                limitations = findings.Limitations,
            };
        }

        var before = Investigation.Findings.Count;
        var completion = Investigation.CompleteTask(task, grounded);
        return completion switch
        {
            Accepted => new
            {
                data = CollaboratorTool.AgentOutputNotice,
                status = "completed",
                taskId,
                agent,
                summary = findings.Summary,
                findings = Investigation.Findings.Skip(before).Select(f => new
                {
                    id = f.Id.Value,
                    f.Statement,
                    kind = f.IsInference ? "inference" : "observation",
                    f.Confidence,
                    evidence = f.Evidence.Select(e => e.Value),
                }),
                recommendations = findings.Recommendations,
                limitations = findings.Limitations,
                droppedUngroundedClaims = dropped,
            },
            Rejected rejected => new { data = CollaboratorTool.AgentOutputNotice, status = "failed", taskId, agent, summary = findings.Summary, reason = rejected.Reason },
        };
    }

    /// <summary>Accounts model usage against the budget; it stops at zero and never goes negative.</summary>
    public void Spend(long tokens, int modelCalls) =>
        Investigation.ConsumeBudget(
            Math.Clamp(tokens, 0, Investigation.Budget.Tokens),
            Math.Clamp(modelCalls, 0, Investigation.Budget.ModelCalls));

    public InvestigationStateView View() => new(
        Investigation.Status.ToString(),
        [.. Investigation.Tasks.Select(t => new TaskView(t.Id.Value, t.Agent, t.Description, t.Status.ToString()))],
        [.. Investigation.Findings.Select(f => new FindingView(f.Id.Value, f.Task.Value, f.Agent, f.Statement, f.IsInference, f.Confidence,
            [.. f.Evidence.Select(e => e.Value)]))],
        [.. Investigation.Conflicts.Select(c => new ConflictView(c.Id.Value, c.First.Value, c.Second.Value, c.Reason, c.State.ToString(), c.Resolution))],
        Investigation.OpenQuestions,
        Investigation.Budget.Tokens,
        Investigation.Budget.ModelCalls,
        [.. Investigation.Policy.RequiredForReport
            .Where(agent => !Investigation.Tasks.Any(t => t.Agent == agent && t.Status == Domain.TaskStatus.Completed))
            .Order(StringComparer.Ordinal)],
        Investigation.Disposition?.ToString(),
        [.. Investigation.Actions.Select(a => new ProposedActionView(a.Id.Value, a.Kind, a.Target, a.Reason, [.. a.Evidence.Select(e => e.Value)],
            a.Status.ToString(), a.ProposedAt))],
        [.. Investigation.InformationRequests.Select(r => new InformationRequestView(r.Id.Value, r.Question, r.Status.ToString(), r.RequestedAt, r.Answer))],
        [.. Investigation.Decisions.Select(d => new HumanDecisionView(d.Id.Value, d.Kind.ToString(), d.Subject, d.Decision, d.Actor, d.Reason, d.At, d.Detail))],
        [.. Investigation.Escalations.Select(e => new EscalationView(e.Subject, e.At))],
        [.. Investigation.PreviousReports.Select(ToContract)]);

    private static InvestigationReport ToContract(Report report) =>
        new(report.Summary, report.Classification, report.Confidence, [.. (report.KeyEvidence ?? []).Select(e => e.Value)]);

    private static Report ToDomain(InvestigationReport report) =>
        new(report.Summary, report.Classification, report.Confidence, [.. report.KeyEvidence.Select(e => new EvidenceId(e))]);

    public InvestigationSnapshot Snapshot() => new(
        View(),
        [.. Investigation.Evidence.Select(e => new EvidenceSnapshot(e.Id.Value, e.Source, e.CollectedAt, e.Content, e.Sha256))],
        Report);

    /// <summary>The manager's state tools, by tool name. Deterministic, in-workflow functions (no Temporal commands).</summary>
    public IReadOnlyDictionary<string, AIFunction> StateTools() => new Dictionary<string, AIFunction>(StringComparer.Ordinal)
    {
        [ToolNames.GetInvestigationState] = AIFunctionFactory.Create(
            View, ToolNames.GetInvestigationState,
            "Returns the investigation state: tasks, finding ids, conflicts, open questions, remaining budget and what the report still needs."),

        [ToolNames.RecordConflict] = AIFunctionFactory.Create(
            ([Description("Id of the first finding, e.g. finding-3")] string firstFindingId,
             [Description("Id of the contradicting finding")] string secondFindingId,
             [Description("Why they contradict each other")] string reason) =>
                Logged(Investigation.RecordConflict(new FindingId(firstFindingId), new FindingId(secondFindingId), reason), () =>
                {
                    var conflict = Investigation.Conflicts[^1];
                    Events?.Add(EventTypes.ConflictDetected, AgentDefinitions.SocManager, new
                    {
                        conflictId = conflict.Id.Value,
                        first = conflict.First.Value,
                        firstAgent = Investigation.Findings.FirstOrDefault(f => f.Id == conflict.First)?.Agent,
                        second = conflict.Second.Value,
                        secondAgent = Investigation.Findings.FirstOrDefault(f => f.Id == conflict.Second)?.Agent,
                        reason = conflict.Reason,
                    });
                }),
            ToolNames.RecordConflict,
            "Records that two findings contradict each other. Then delegate a verification task and call resolve_conflict."),

        [ToolNames.ResolveConflict] = AIFunctionFactory.Create(
            ([Description("Conflict id, e.g. conflict-1")] string conflictId,
             [Description("How the evidence settles it, or why it cannot be settled")] string resolution,
             [Description("True when resolved; false to mark it unresolved (the report must say so)")] bool resolved) =>
                Logged(resolved
                    ? Investigation.ResolveConflict(new ConflictId(conflictId), resolution)
                    : Investigation.MarkConflictUnresolved(new ConflictId(conflictId), resolution), () =>
                        Events?.Add(EventTypes.ConflictResolved, AgentDefinitions.SocManager, new { conflictId, resolved, resolution })),
            ToolNames.ResolveConflict,
            "Resolves a recorded conflict, or marks it unresolved when the evidence cannot decide."),

        [ToolNames.AddOpenQuestion] = AIFunctionFactory.Create(
            ([Description("A question a human analyst should check")] string question) => Outcome(Investigation.AddOpenQuestion(question)),
            ToolNames.AddOpenQuestion,
            "Records an open question for the human analyst."),

        [ToolNames.SubmitReport] = AIFunctionFactory.Create(
            ([Description("What happened, in a few sentences, separating facts from inferences")] string summary,
             [Description("true_positive, false_positive or inconclusive")] string classification,
             [Description("Confidence between 0 and 1")] double confidence,
             [Description("Evidence ids the conclusion rests on (at least one; ids the tools returned)")] string[] keyEvidence) =>
                Classifications.Contains(classification)
                    ? Outcome(Investigation.SubmitReport(new Report(summary, classification, Math.Clamp(confidence, 0, 1),
                        [.. (keyEvidence ?? []).Select(e => new EvidenceId(e))])))
                    : new { status = "rejected", reason = $"Classification must be one of: {string.Join(", ", Classifications.Order(StringComparer.Ordinal))}." },
            ToolNames.SubmitReport,
            "Submits the investigation report. Refused until forensics and risk_assessment have completed and no conflict is open, " +
            "and unless keyEvidence cites evidence recorded in this investigation."),
    };

    /// <summary>The tool result; <paramref name="log"/> runs only when the domain accepted the change.</summary>
    private static object Logged(DomainResult result, Action log)
    {
        if (result is Accepted)
        {
            log();
        }

        return Outcome(result);
    }

    private static object Outcome(DomainResult result) => result switch
    {
        Accepted accepted => new { status = "accepted", detail = accepted.Detail },
        Rejected rejected => new { status = "rejected", reason = rejected.Reason },
    };

    private static List<EvidenceId> Grounded(IReadOnlyList<string> references, HashSet<string> known) =>
        [.. references.Where(known.Contains).Distinct(StringComparer.Ordinal).Select(r => new EvidenceId(r))];
}
