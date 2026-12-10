using Vigil.Contracts.Memory;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// When two lessons contradict each other: both are lessons in use in the same scope, both name a correct
/// verdict, the verdicts differ, and they share at least one entity. Deterministic; no model decides it. The PostgreSQL
/// store applies the same rule in SQL (<see cref="PostgresMemoryStore"/>).
/// </summary>
public static class MemoryConflicts
{
    public static bool Contradicts(MemoryItem candidate, MemoryItem existing)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(existing);
        var (a, b) = (candidate.Write, existing.Write);
        return a.Kind == MemoryKinds.Lesson && b.Kind == MemoryKinds.Lesson
            && existing.Status == MemoryStatuses.InUse
            && a.Scope == b.Scope
            && a.Id != b.Id
            && a.Classification is not null && b.Classification is not null
            && a.Classification != b.Classification
            && a.Entities.Intersect(b.Entities, StringComparer.Ordinal).Any();
    }

    /// <summary>Why a lesson cannot go back in use yet.</summary>
    public static string StillContradicts(string itemId, IEnumerable<string> inUse) =>
        $"Lesson '{itemId}' contradicts {string.Join(", ", inUse.Select(id => $"'{id}'"))} in use; take that out of use first.";
}
