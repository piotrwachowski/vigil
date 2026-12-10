using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Contracts.Events;

namespace Vigil.Contracts.Persistence;

// Ports implemented by Vigil.Infrastructure (PostgreSQL) and used by activities on the worker. Every write is
// idempotent by id, because activities can run more than once.

/// <summary>The investigation registry (header used by the context broker).</summary>
/// <param name="MemoryScope">The memory partition the investigation reads and writes, from the workflow input;
/// memory reads look it up here, so neither a model nor a tool argument can choose it.</param>
public sealed record InvestigationRecord(string Id, string Scenario, string Alert, DateTimeOffset StartedAt, string MemoryScope = Memory.MemoryScopes.Default)
{
    /// <summary>
    /// Whether <paramref name="other"/> is this registration again (a retried write): the same fields, the start time to the
    /// microsecond PostgreSQL keeps.
    /// </summary>
    public bool IsSameRegistration(InvestigationRecord other) =>
        other is not null && other.Id == Id && other.Scenario == Scenario && other.Alert == Alert && other.MemoryScope == MemoryScope
        && Math.Abs((other.StartedAt - StartedAt).Ticks) < TimeSpan.TicksPerMicrosecond;
}

public interface IInvestigationStore
{
    /// <summary>
    /// Registers an investigation; a second call with the same id changes nothing. Returns false when the id belongs to
    /// another investigation (a different start, scenario, alert or scope): an id Temporal no longer knows must not add a
    /// second run to an old record. A retry of the same registration returns true.
    /// </summary>
    Task<bool> RegisterAsync(InvestigationRecord investigation, CancellationToken cancellationToken = default);

    Task<InvestigationRecord?> GetAsync(string investigationId, CancellationToken cancellationToken = default);
}

/// <summary>The append-only investigation event log.</summary>
public interface IEventLog
{
    /// <summary>
    /// Appends events in order; an event whose id already exists is skipped. Sequence numbers become visible to readers in
    /// increasing order (a reader never sees seq n+1 before n is committed).
    /// </summary>
    Task AppendAsync(IReadOnlyList<InvestigationEvent> events, CancellationToken cancellationToken = default);

    /// <summary>Events of one investigation with <c>seq</c> greater than <paramref name="afterSeq"/>, in order (at most <paramref name="limit"/>).</summary>
    Task<IReadOnlyList<StoredEvent>> ReadAsync(
        string investigationId, long afterSeq = 0, int limit = int.MaxValue, CancellationToken cancellationToken = default);

    /// <summary>Events of every investigation with <c>seq</c> greater than <paramref name="afterSeq"/>, in order (read models).</summary>
    Task<IReadOnlyList<StoredEvent>> ReadAllAsync(long afterSeq, int limit, CancellationToken cancellationToken = default);
}

/// <summary>
/// "New events were appended" signals (PostgreSQL <c>LISTEN/NOTIFY</c>). A signal carries no data: a subscriber re-reads
/// the log from its last sequence number, so a missed or coalesced signal never loses an event.
/// </summary>
public interface IEventNotifications
{
    /// <summary>Subscribes to appends of one investigation, or of every investigation when <paramref name="investigationId"/> is null.</summary>
    IEventSubscription Subscribe(string? investigationId);
}

public interface IEventSubscription : IDisposable
{
    /// <summary>Waits for a signal (true) or the timeout (false). Signals arriving meanwhile coalesce into one.</summary>
    ValueTask<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>Immutable artifacts (evidence, findings). Content stays here; payloads carry <see cref="ArtifactRef"/>s.</summary>
public interface IArtifactStore
{
    /// <summary>Stores an artifact; an existing id is left unchanged.</summary>
    Task PutAsync(Artifact artifact, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Artifact>> ListAsync(
        string investigationId, IReadOnlyCollection<string>? kinds = null, CancellationToken cancellationToken = default);
}

/// <summary>Every context packet an agent was given.</summary>
public interface IContextPacketStore
{
    /// <summary>Stores a packet; an existing id is left unchanged.</summary>
    Task SaveAsync(ContextPacket packet, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ContextPacket>> ListAsync(string investigationId, CancellationToken cancellationToken = default);
}

/// <summary>The agent catalog as published by the worker (read-only for the API's Agent Explorer).</summary>
public interface IAgentDefinitionStore
{
    /// <summary>Publishes specs keyed by name and instructions version; existing versions are left unchanged.</summary>
    Task PublishAsync(IReadOnlyList<AgentSpec> specs, DateTimeOffset publishedAt, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentSpec>> ListAsync(CancellationToken cancellationToken = default);
}
