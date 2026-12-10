using Vigil.Contracts.Context;

namespace Vigil.Contracts.Agents;

/// <summary>Where a collaborator agent runs relative to the agent that calls it.</summary>
public enum AgentPlacement
{
    /// <summary>A nested <c>TemporalAgent</c> inside the caller's workflow, called as a tool (Temporal's agent-as-tool).</summary>
    InWorkflow,

    /// <summary>Its own <c>SpecialistWorkflow</c> child workflow, started by a delegation tool.</summary>
    ChildWorkflow,
}

/// <summary>
/// A resolved, pinned agent definition as recorded in workflow history by the <c>ResolveAgents</c> activity.
/// Workflows build agents only from specs, so a catalog change never affects a running investigation.
/// </summary>
/// <param name="Name">Catalog name, e.g. <c>threat_intel</c>. Also the suffix of the tool that calls this agent.</param>
/// <param name="Description">What the agent does; becomes the description of the tool that calls it.</param>
/// <param name="ModelAlias">Logical model name, resolved to a chat client on the worker only.</param>
/// <param name="Instructions">System instructions (from the versioned prompt file).</param>
/// <param name="InstructionsVersion">Short SHA-256 of <paramref name="Instructions"/>, for audit.</param>
/// <param name="Tools">Allowlisted I/O tool names (read-only activities).</param>
/// <param name="Collaborators">Agents this agent may call, as tools (<see cref="AgentPlacement"/> of each decides how).</param>
/// <param name="Placement">How callers run this agent.</param>
/// <param name="MaxModelCalls">Cap on model calls per run (<c>MaximumIterationsPerRun</c>).</param>
/// <param name="Context">What the context broker may put into this agent's context packet.</param>
public sealed record AgentSpec(
    string Name,
    string Description,
    string ModelAlias,
    string Instructions,
    string InstructionsVersion,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Collaborators,
    AgentPlacement Placement,
    int MaxModelCalls,
    ContextPolicy Context);

/// <summary>
/// The specs one workflow needs: its root agent, every agent reachable from it through <see cref="AgentPlacement.InWorkflow"/>
/// collaborators, and the direct <see cref="AgentPlacement.ChildWorkflow"/> collaborators (whose tools it builds).
/// </summary>
public sealed record AgentSpecSet(string Root, IReadOnlyList<AgentSpec> Agents)
{
    public AgentSpec Get(string name) =>
        Agents.FirstOrDefault(agent => agent.Name == name)
        ?? throw new KeyNotFoundException($"Agent '{name}' is not in the resolved spec set for '{Root}'.");
}
