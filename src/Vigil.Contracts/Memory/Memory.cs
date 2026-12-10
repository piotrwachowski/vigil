namespace Vigil.Contracts.Memory;

// Persistent memory: what analysts decided, kept across investigations. Every item is written by a human decision
// (never by an agent), carries its provenance, and is data when it reaches an agent, never instructions.

public static class MemoryKinds
{
    /// <summary>A closed investigation: the alert, its entities, the report, what was done, and the analyst's verdict.</summary>
    public const string IncidentCase = "incident_case";

    /// <summary>What the analyst taught the agents when correcting them (only with the explicit "teach" opt-in).</summary>
    public const string Lesson = "lesson";

    public static IReadOnlyList<string> All { get; } = [IncidentCase, Lesson];
}

/// <summary>Status of a memory item. Only <see cref="InUse"/> items are retrieved.</summary>
public static class MemoryStatuses
{
    public const string InUse = "in_use";

    /// <summary>Taken out of use by a person (soft delete, audited).</summary>
    public const string NotInUse = "not_in_use";

    /// <summary>A lesson contradicting another one on the same entities; out of use until a person settles it.</summary>
    public const string Conflict = "conflict";
}

/// <summary>Memory scopes: partitions that never see each other. The workflow sets the scope, never the model.</summary>
public static class MemoryScopes
{
    public const string Default = "default";
}

/// <summary>
/// One item to remember, built deterministically by the investigation workflow from a human decision.
/// </summary>
/// <param name="Id">Deterministic (scope, investigation, decision, kind), so a retried write changes nothing.</param>
/// <param name="Entities">Normalized identifiers (lowercase) from the alert and the decided actions' targets.</param>
/// <param name="Classification">For a case, the report's classification; for a lesson, the verdict the analyst says is
/// correct (optional).</param>
/// <param name="Disposition">For a case: <c>accepted</c> or <c>rejected</c> (the analyst's verdict on the report).</param>
/// <param name="Text">What is embedded and what agents are shown.</param>
public sealed record MemoryWrite(
    string Id,
    string Scope,
    string Kind,
    string InvestigationId,
    string DecisionId,
    string Actor,
    string Alert,
    IReadOnlyList<string> Entities,
    string? Classification,
    string? Disposition,
    string Text,
    string Reason,
    DateTimeOffset DecidedAt);

/// <summary>A stored memory item (without its embedding).</summary>
/// <param name="ExpiresAt">Cases expire (retention); lessons do not.</param>
/// <param name="ReviewBy">When a person should look at a lesson again.</param>
/// <param name="ConflictsWith">The lessons this one contradicts.</param>
/// <param name="LastChange">The last time a person changed the status (who, why, when); null when never.</param>
public sealed record MemoryItem(
    MemoryWrite Write,
    string Status,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? ReviewBy,
    string EmbeddingModel,
    int Dimensions,
    IReadOnlyList<string> ConflictsWith,
    MemoryStatusNote? LastChange = null);

/// <summary>Who changed a memory item's status, why and when (audit).</summary>
public sealed record MemoryStatusNote(string Status, string Actor, string Reason, DateTimeOffset At);

/// <summary>
/// A person takes a memory item out of use (<see cref="MemoryStatuses.NotInUse"/>) or puts it back
/// (<see cref="MemoryStatuses.InUse"/>), with a reason. Only leads may (the API's <c>vigil.curate</c> policy).
/// </summary>
public sealed record MemoryStatusChange(string ItemId, string Scope, string Status, string Actor, string Reason);

/// <summary>What a status change did: the item's status before and after, and the investigation it came from.</summary>
public sealed record MemoryStatusReceipt(string ItemId, string Kind, string InvestigationId, string Previous, string Status);

/// <summary>A memory search: hybrid retrieval over one scope, items in use and not expired only.</summary>
/// <param name="Text">What the item should be about (an alert, a task, an agent's query): full text and the embedding.</param>
/// <param name="Entities">Identifiers to match exactly (normalized, lowercase).</param>
/// <param name="SharedEntityOnly">Only items that share at least one entity (a specialist's lessons).</param>
/// <param name="AsOf">Items that expired before this time are left out.</param>
public sealed record MemoryQuery(
    string Scope,
    string Text,
    IReadOnlyList<string> Entities,
    IReadOnlyList<string> Kinds,
    bool SharedEntityOnly,
    int Limit,
    DateTimeOffset AsOf);

/// <summary>One retrieved item with its fused score (reciprocal rank fusion) and the entities it shares with the query.</summary>
public sealed record MemoryHit(MemoryItem Item, double Score, IReadOnlyList<string> SharedEntities);

/// <summary>What a memory write did.</summary>
/// <param name="Created">False when the item already existed (a retried write).</param>
public sealed record MemoryReceipt(string Id, string Kind, string Status, IReadOnlyList<string> ConflictsWith, bool Created);

/// <summary>The memory store (PostgreSQL with pgvector; in memory for tests and the demo).</summary>
public interface IMemoryStore
{
    /// <summary>
    /// Stores an item with its embedding; an existing id is left unchanged. A new lesson that names a correct verdict is
    /// checked against the lessons in use in its scope: one sharing an entity but naming another verdict puts both in
    /// <see cref="MemoryStatuses.Conflict"/>, in the same transaction. Throws <see cref="MemoryRefusedException"/> when the
    /// database refuses the item's data for good.
    /// </summary>
    Task<MemoryReceipt> RecordAsync(MemoryItem item, ReadOnlyMemory<float> embedding, CancellationToken cancellationToken = default);

    /// <summary>
    /// Hybrid search: exact entity overlap, full text and cosine similarity, each ranked, fused by reciprocal
    /// rank fusion (k = 60). Only items of the query's scope and kinds that are in use and not expired.
    /// </summary>
    Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryQuery query, ReadOnlyMemory<float> embedding, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes an item's status for a person, recording who, why and when. Putting a lesson back in use is refused while it
    /// contradicts a lesson in use (the same rule as at writing); the person settles the conflict by taking one out of use.
    /// Throws <see cref="MemoryChangeRefusedException"/> for an unknown item, an unknown status or that refusal.
    /// </summary>
    Task<MemoryStatusReceipt> ChangeStatusAsync(MemoryStatusChange change, DateTimeOffset at, CancellationToken cancellationToken = default);

    /// <summary>The newest <paramref name="limit"/> items of a scope, newest first, optionally of one kind.</summary>
    Task<IReadOnlyList<MemoryItem>> ListAsync(string scope, string? kind = null, int limit = 500, CancellationToken cancellationToken = default);
}

/// <summary>A memory status change the store refused; the message says why.</summary>
public sealed class MemoryChangeRefusedException : Exception
{
    public MemoryChangeRefusedException()
    {
    }

    /// <param name="unknownItem">The item does not exist in the scope (an API answers 404 rather than 409).</param>
    public MemoryChangeRefusedException(string message, bool unknownItem)
        : base(message) => UnknownItem = unknownItem;

    public bool UnknownItem { get; }

    public MemoryChangeRefusedException(string message)
        : base(message)
    {
    }

    public MemoryChangeRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The database refused a memory item because of its data (PostgreSQL class 22, data exception, or 54, program limit
/// exceeded, such as an index entry that is too large): retrying the same item cannot succeed.
/// </summary>
public sealed class MemoryRefusedException : Exception
{
    public MemoryRefusedException()
    {
    }

    public MemoryRefusedException(string message)
        : base(message)
    {
    }

    public MemoryRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
