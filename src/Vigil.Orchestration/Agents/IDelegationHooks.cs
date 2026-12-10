using Vigil.Contracts.Agents;

namespace Vigil.Orchestration.Agents;

/// <summary>Whether a delegation may run; a refusal reason goes back to the model as the tool result.</summary>
public sealed record DelegationDecision(bool Allowed, string? TaskId, string? RefusalReason)
{
    public static DelegationDecision Allow(string taskId) => new(true, taskId, null);

    public static DelegationDecision Refuse(string reason) => new(false, null, reason);
}

/// <summary>
/// Guardrails and bookkeeping around the root agent's delegations (the investigation workflow's manager): the
/// investigation state decides whether a delegation may run, and records and grounds its result. Workflow code only.
/// </summary>
public interface IDelegationHooks
{
    DelegationDecision BeforeDelegation(string agent, string task);

    /// <summary>Records the result and returns what the model sees as the tool result.</summary>
    Task<object> AfterDelegationAsync(string agent, string taskId, SpecialistResult result);
}
