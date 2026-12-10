using System.Text.Json;

namespace Vigil.Contracts.Agents;

/// <summary>Input of an investigation workflow.</summary>
/// <param name="InvestigationId">Also the workflow id.</param>
/// <param name="Scenario">Synthetic scenario the read-only tools query, e.g. <c>suspicious-laptop</c>.</param>
/// <param name="Alert">The alert text the SOC Manager starts from.</param>
/// <param name="Settings">Budgets and limits; defaults when null.</param>
/// <param name="Carry">State carried over by continue-as-new; null on the first run.</param>
/// <param name="MemoryScope">The memory partition; <c>default</c> when null. Evals give each trial its own.</param>
public sealed record InvestigationRequest(
    string InvestigationId,
    string Scenario,
    string Alert,
    InvestigationSettings? Settings = null,
    InvestigationCarry? Carry = null,
    string? MemoryScope = null) : IInvestigationScoped
{
    /// <summary>The memory partition this investigation reads and writes; set by the caller, never by a model.</summary>
    public string EffectiveMemoryScope => string.IsNullOrWhiteSpace(MemoryScope) ? Memory.MemoryScopes.Default : MemoryScope;
}

/// <summary>Budgets and limits of one investigation.</summary>
/// <param name="TokenBudget">Tokens all agents together may spend.</param>
/// <param name="ModelCallBudget">Model calls all agents together may make.</param>
/// <param name="MaxTasksPerAgent">Delegation cap per specialist.</param>
/// <param name="MaxRounds">Manager rounds (each up to the manager's iteration cap) before the run stops without a report.</param>
/// <param name="ContinueAsNewAfterEvents">Continue-as-new once history exceeds this many events (0: only when Temporal suggests it).</param>
/// <param name="ManagerIterationsPerRound">Overrides the manager's model-call cap per round (null: the catalog value).</param>
/// <param name="RequireReview">Wait for the analyst's review of the report (<c>SubmitReview</c>) before closing.</param>
/// <param name="HumanSla">Response SLA of a human task (approval, question, review); past it the task is escalated. Default 4 hours.</param>
/// <param name="InformationTimeout">How long the manager waits for an answer before continuing without one. Default 24 hours.</param>
/// <param name="MaxReviewCycles">How often the analyst may send the report back for more investigation.</param>
public sealed record InvestigationSettings(
    long TokenBudget = 400_000,
    int ModelCallBudget = 200,
    int MaxTasksPerAgent = 3,
    int MaxRounds = 6,
    int ContinueAsNewAfterEvents = 0,
    int? ManagerIterationsPerRound = null,
    bool RequireReview = true,
    TimeSpan? HumanSla = null,
    TimeSpan? InformationTimeout = null,
    int MaxReviewCycles = 3)
{
    public TimeSpan EffectiveHumanSla => HumanSla ?? TimeSpan.FromHours(4);

    public TimeSpan EffectiveInformationTimeout => InformationTimeout ?? TimeSpan.FromHours(24);
}

/// <summary>What continue-as-new carries into the next run.</summary>
/// <param name="Specs">The pinned agent specs of the first run, so a continued investigation keeps its prompts.</param>
/// <param name="ReviewCycle">Review cycles started so far (1 + times the analyst requested more).</param>
/// <param name="CycleFirstRound">The first round of the current review cycle (<c>MaxRounds</c> counts per cycle).</param>
/// <remarks>
/// Continue-as-new happens only between manager rounds, when no approval or question is pending: the approvals of a
/// round are decided before the round ends, and a question is answered inside the tool call that asked it. So the
/// manager's session never carries an unanswered approval request; the decided actions travel in <see cref="State"/>.
/// </remarks>
public sealed record InvestigationCarry(
    int NextRound,
    AgentSpecSet Specs,
    JsonElement ManagerSession,
    InvestigationSnapshot State,
    IReadOnlyList<SpecialistFindings> Findings,
    IReadOnlyDictionary<string, int> DelegationsPerAgent,
    int ContextSequence,
    int ContinuedAsNew,
    int ReviewCycle = 1,
    int CycleFirstRound = 1);

public sealed record InvestigationOutcome(
    string InvestigationId,
    string Summary,
    IReadOnlyList<SpecialistFindings> Findings,
    InvestigationReport? Report = null,
    InvestigationStateView? State = null);

/// <summary>The submitted report.</summary>
/// <param name="Classification"><c>true_positive</c>, <c>false_positive</c> or <c>inconclusive</c>.</param>
public sealed record InvestigationReport(string Summary, string Classification, double Confidence, IReadOnlyList<string> KeyEvidence);

/// <summary>A task the manager (or a specialist) delegates to a specialist running in its own child workflow.</summary>
/// <param name="RequestedBy">The agent that delegated the task.</param>
/// <param name="MaxTasksPerAgent">
/// The investigation's <see cref="InvestigationSettings.MaxTasksPerAgent"/>, applied to the specialist's own sub-agents: each
/// runs at most this many times in the specialist's workflow. Null: the default setting.
/// </param>
public sealed record SpecialistTask(
    string InvestigationId, string Scenario, string Agent, string Task, string RequestedBy = "soc_manager", int? MaxTasksPerAgent = null)
    : IInvestigationScoped;

/// <summary>What a specialist workflow returns: its findings and what it spent (all agents in its workflow).</summary>
public sealed record SpecialistResult(SpecialistFindings Findings, long Tokens, int ModelCalls);

/// <summary>
/// Structured output of every specialist and sub-agent. Observations are what the data shows; inferences are
/// conclusions with a confidence; both cite evidence references (ids returned by the read-only tools).
/// </summary>
public sealed record SpecialistFindings(
    string Agent,
    string Summary,
    IReadOnlyList<Observation> Observations,
    IReadOnlyList<Inference> Inferences,
    IReadOnlyList<string> Recommendations,
    IReadOnlyList<string> Limitations)
{
    /// <summary>
    /// The findings as <paramref name="agent"/>'s, with every list present: structured output from a real model can
    /// carry <c>null</c> where the schema says list, and code downstream (grounding, storage) must not have to care. A NUL
    /// character in the model's text becomes U+FFFD, because PostgreSQL cannot store NUL in text.
    /// </summary>
    public SpecialistFindings Normalized(string agent) => new(
        agent,
        Storable(Summary),
        [.. (Observations ?? []).Where(o => o is not null)
            .Select(o => o with { Statement = Storable(o.Statement), EvidenceRefs = [.. (o.EvidenceRefs ?? []).Select(Storable)] })],
        [.. (Inferences ?? []).Where(i => i is not null)
            .Select(i => i with { Statement = Storable(i.Statement), EvidenceRefs = [.. (i.EvidenceRefs ?? []).Select(Storable)] })],
        [.. (Recommendations ?? []).Select(Storable)],
        [.. (Limitations ?? []).Select(Storable)]);

    /// <summary>Model text as PostgreSQL can store it: null as empty, NUL as U+FFFD.</summary>
    public static string Storable(string? text) => (text ?? string.Empty).Replace('\0', '�');
}

public sealed record Observation(string Statement, IReadOnlyList<string> EvidenceRefs);

/// <summary>A conclusion drawn from evidence; <c>Confidence</c> is 0.0 to 1.0.</summary>
public sealed record Inference(string Statement, double Confidence, IReadOnlyList<string> EvidenceRefs);

/// <summary>Query result of a running agent workflow (Temporal UI and debugging).</summary>
public sealed record AgentRunStatus(string Agent, string Step, int Delegations, int CompletedDelegations);
