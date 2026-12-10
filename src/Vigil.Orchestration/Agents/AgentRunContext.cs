using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Temporalio.Workflows;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Agents;

/// <summary>
/// Workflow-owned state shared by the agents of one workflow run: the investigation scope, the event buffer, a ledger
/// of delegations, the model usage of every agent in this workflow, and optional delegation hooks (the investigation
/// state). Lives in workflow memory and is rebuilt deterministically on replay; its counters are carried across
/// continue-as-new so ids never repeat. Workflow code only.
/// </summary>
public sealed class AgentRunContext(string investigationId, string scenario, WorkflowEvents events)
{
    private readonly Dictionary<string, int> _delegationsPerAgent = new(StringComparer.Ordinal);
    private readonly List<SpecialistFindings> _findings = [];
    private int _contextSequence;

    public string InvestigationId { get; } = investigationId;

    public string Scenario { get; } = scenario;

    public WorkflowEvents Events { get; } = events;

    /// <summary>Guardrails and bookkeeping for the root agent's delegations (null in specialist workflows).</summary>
    public IDelegationHooks? Hooks { get; set; }

    public int Delegations { get; private set; }

    public int CompletedDelegations { get; private set; }

    /// <summary>Tokens spent by the agents of this workflow (as reported by the provider).</summary>
    public long Tokens { get; private set; }

    /// <summary>Model calls made by the agents of this workflow.</summary>
    public int ModelCalls { get; private set; }

    public IReadOnlyDictionary<string, int> DelegationsPerAgent => _delegationsPerAgent;

    /// <summary>
    /// The investigation's <see cref="InvestigationSettings.MaxTasksPerAgent"/>: how often one collaborator may run in this
    /// workflow when no delegation hooks decide (a specialist's sub-agents).
    /// </summary>
    public int MaxTasksPerAgent { get; init; } = new InvestigationSettings().MaxTasksPerAgent;

    /// <summary>
    /// Why <paramref name="agent"/> may not run again in this workflow, or null. Counted before the first await of a call,
    /// so the calls of one model response that run in parallel are counted too.
    /// </summary>
    public string? CapRefusal(string agent) =>
        _delegationsPerAgent.GetValueOrDefault(agent) >= MaxTasksPerAgent
            ? $"Delegation cap reached for '{agent}' ({MaxTasksPerAgent} tasks). Work with the findings you have."
            : null;

    public int ContextSequence => _contextSequence;

    /// <summary>Findings returned to the workflow's root agent by its collaborators, in completion order.</summary>
    public IReadOnlyList<SpecialistFindings> Findings => _findings;

    /// <summary>Continues the counters and findings of a previous run (continue-as-new).</summary>
    public void Restore(InvestigationCarry carry)
    {
        ArgumentNullException.ThrowIfNull(carry);
        foreach (var (agent, count) in carry.DelegationsPerAgent)
        {
            _delegationsPerAgent[agent] = count;
        }

        _contextSequence = carry.ContextSequence;
        _findings.AddRange(carry.Findings);
        Delegations = CompletedDelegations = _delegationsPerAgent.Values.Sum();
    }

    /// <summary>Registers a delegation and returns its 1-based sequence number for that agent (part of ids).</summary>
    public int StartDelegation(string agent)
    {
        Delegations++;
        var sequence = _delegationsPerAgent.GetValueOrDefault(agent) + 1;
        _delegationsPerAgent[agent] = sequence;
        return sequence;
    }

    /// <param name="findings">What the collaborator returned.</param>
    /// <param name="record">True when the root agent called it (its findings belong to the workflow's outcome).</param>
    public void CompleteDelegation(SpecialistFindings findings, bool record)
    {
        CompletedDelegations++;
        if (record)
        {
            _findings.Add(findings);
        }
    }

    /// <summary>Adds the usage of one agent run (tokens and model calls).</summary>
    public void AddUsage(AgentResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        Tokens += response.Usage?.TotalTokenCount ?? 0;
        ModelCalls += response.Messages.Count(message => message.Role == ChatRole.Assistant);
    }

    /// <summary>Adds the usage reported by a child workflow.</summary>
    public void AddUsage(long tokens, int modelCalls)
    {
        Tokens += tokens;
        ModelCalls += modelCalls;
    }

    /// <summary>The context broker builds (and records) what <paramref name="agent"/> gets for <paramref name="task"/>.</summary>
    public async Task<ContextPacket> BuildContextAsync(AgentSpec agent, string requestedBy, string task)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var request = new ContextRequest(InvestigationId, agent.Name, requestedBy, task, Workflow.Info.WorkflowId, ++_contextSequence, agent.Context);
        return await Workflow.ExecuteActivityAsync(
            (InvestigationActivities a) => a.BuildContextAsync(request),
            WorkflowDefaults.BuildContext).ConfigureAwait(true);
    }

    /// <summary>Stores findings as an artifact and returns its reference (claim-check).</summary>
    public async Task<ArtifactRef> StoreFindingsAsync(string artifactId, SpecialistFindings findings)
    {
        var request = new FindingsArtifactRequest(artifactId, InvestigationId, Workflow.Info.WorkflowId, findings);
        return await Workflow.ExecuteLocalActivityAsync(
            (InvestigationActivities a) => a.StoreFindingsAsync(request),
            WorkflowDefaults.LocalWrites).ConfigureAwait(true);
    }
}
