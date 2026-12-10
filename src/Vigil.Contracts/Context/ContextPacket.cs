using Vigil.Contracts.Artifacts;

namespace Vigil.Contracts.Context;

/// <summary>
/// Declarative access policy of an agent: which artifact kinds, produced by which agents, may enter its context
/// packet, and the packet's token budget. Part of the pinned agent spec.
/// </summary>
/// <param name="Memory">What the agent may read from persistent memory; none when null.</param>
public sealed record ContextPolicy(IReadOnlyList<string> ArtifactKinds, IReadOnlyList<string> FromAgents, int MaxTokens, MemoryPolicy? Memory = null)
{
    /// <summary>Only the investigation header and the task.</summary>
    public static ContextPolicy TaskOnly(int maxTokens = 2_000) => new([], [], maxTokens);
}

/// <summary>
/// An agent's read rule for persistent memory: which kinds, and whether only items sharing an entity with its
/// task. The broker adds at most <paramref name="MaxItems"/> to the packet, as data.
/// </summary>
public sealed record MemoryPolicy(IReadOnlyList<string> Kinds, bool SharedEntityOnly, int MaxItems);

/// <summary>Input of the context broker for one agent invocation.</summary>
/// <param name="Sequence">Per-workflow counter; makes the packet id deterministic.</param>
public sealed record ContextRequest(
    string InvestigationId,
    string Agent,
    string RequestedBy,
    string Task,
    string WorkflowId,
    int Sequence,
    ContextPolicy Policy);

/// <summary>
/// Exactly what one agent invocation was given (persisted, so the Context Inspector can show and diff it).
/// <see cref="EstimatedTokens"/> is an estimate (about four characters per token).
/// </summary>
public sealed record ContextPacket(
    string Id,
    string InvestigationId,
    string Agent,
    string WorkflowId,
    string Text,
    string Sha256,
    int EstimatedTokens,
    IReadOnlyList<ArtifactRef> Sources,
    DateTimeOffset CreatedAt);
