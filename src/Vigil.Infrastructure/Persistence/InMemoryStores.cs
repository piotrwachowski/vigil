using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Contracts.Events;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Persistence;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// In-process implementations of the persistence ports with the same idempotency contract as <see cref="PostgresStores"/>.
/// For tests, the crash/resume harness and the credential-free demo only; the worker uses them only when explicitly
/// configured (<c>Vigil:Persistence:Mode=InMemory</c>). Nothing survives the process.
/// </summary>
public sealed class InMemoryStores
    : IInvestigationStore, IEventLog, IArtifactStore, IContextPacketStore, IAgentDefinitionStore, IEventNotifications, IMemoryStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, InvestigationRecord> _investigations = new(StringComparer.Ordinal);
    private readonly List<StoredEvent> _events = [];
    private readonly HashSet<string> _eventIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Artifact> _artifacts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ContextPacket> _packets = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string), (AgentSpec Spec, DateTimeOffset At)> _definitions = [];
    private readonly Dictionary<string, (MemoryItem Item, float[] Embedding)> _memory = new(StringComparer.Ordinal);
    private readonly EventSignalHub _signals = new();
    private long _seq;

    /// <summary>Every event of every investigation, in order (tests).</summary>
    public IReadOnlyList<StoredEvent> AllEvents
    {
        get
        {
            lock (_lock)
            {
                return [.. _events];
            }
        }
    }

    public Task<bool> RegisterAsync(InvestigationRecord investigation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(investigation);
        PostgresText.Check(investigation.Alert);
        lock (_lock)
        {
            return Task.FromResult(_investigations.TryAdd(investigation.Id, investigation)
                || _investigations[investigation.Id].IsSameRegistration(investigation));
        }
    }

    public Task<InvestigationRecord?> GetAsync(string investigationId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_investigations.GetValueOrDefault(investigationId));
        }
    }

    public Task AppendAsync(IReadOnlyList<InvestigationEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        foreach (var e in events)
        {
            PostgresText.Check(e.Actor);
            PostgresText.CheckJson(e.Payload);
        }

        List<string> touched;
        lock (_lock)
        {
            var appended = events.Where(e => _eventIds.Add(e.EventId)).ToList();
            foreach (var e in appended)
            {
                _events.Add(new StoredEvent(++_seq, e, DateTimeOffset.UtcNow));
            }

            touched = [.. appended.Select(e => e.InvestigationId).Distinct(StringComparer.Ordinal)];
        }

        foreach (var investigationId in touched)
        {
            _signals.Publish(investigationId);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredEvent>> ReadAsync(
        string investigationId, long afterSeq = 0, int limit = int.MaxValue, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<StoredEvent>>(
                [.. _events.Where(e => e.Event.InvestigationId == investigationId && e.Seq > afterSeq).Take(limit)]);
        }
    }

    public Task<IReadOnlyList<StoredEvent>> ReadAllAsync(long afterSeq, int limit, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<StoredEvent>>([.. _events.Where(e => e.Seq > afterSeq).Take(limit)]);
        }
    }

    public IEventSubscription Subscribe(string? investigationId) => _signals.Subscribe(investigationId);

    public Task PutAsync(Artifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        PostgresText.Check(artifact.Content);
        PostgresText.Check(artifact.Summary);
        lock (_lock)
        {
            _artifacts.TryAdd(artifact.Id, artifact);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Artifact>> ListAsync(
        string investigationId, IReadOnlyCollection<string>? kinds = null, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<Artifact>>([.. _artifacts.Values
                .Where(a => a.InvestigationId == investigationId && (kinds is null || kinds.Contains(a.Kind)))
                .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal)]);
        }
    }

    public Task SaveAsync(ContextPacket packet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        PostgresText.Check(packet.Text);
        lock (_lock)
        {
            _packets.TryAdd(packet.Id, packet);
        }

        return Task.CompletedTask;
    }

    Task<IReadOnlyList<ContextPacket>> IContextPacketStore.ListAsync(string investigationId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<ContextPacket>>([.. _packets.Values
                .Where(p => p.InvestigationId == investigationId)
                .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal)]);
        }
    }

    public Task PublishAsync(IReadOnlyList<AgentSpec> specs, DateTimeOffset publishedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specs);
        lock (_lock)
        {
            foreach (var spec in specs)
            {
                _definitions.TryAdd((spec.Name, spec.InstructionsVersion), (spec, publishedAt));
            }
        }

        return Task.CompletedTask;
    }

    Task<IReadOnlyList<AgentSpec>> IAgentDefinitionStore.ListAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<AgentSpec>>([.. _definitions.Values
                .OrderBy(d => d.Spec.Name, StringComparer.Ordinal).ThenByDescending(d => d.At).Select(d => d.Spec)]);
        }
    }

    public Task<MemoryReceipt> RecordAsync(MemoryItem item, ReadOnlyMemory<float> embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var w = item.Write;
        if (new[] { w.Text, w.Reason, w.Alert, w.Actor }.Concat(w.Entities).Any(t => t?.Contains('\0', StringComparison.Ordinal) == true))
        {
            // What the PostgreSQL store reports for SQLSTATE 22021.
            throw new MemoryRefusedException($"The database refused memory item '{w.Id}': 22021 NUL character in text");
        }

        lock (_lock)
        {
            if (_memory.TryGetValue(item.Write.Id, out var existing))
            {
                return Task.FromResult(new MemoryReceipt(existing.Item.Write.Id, existing.Item.Write.Kind, existing.Item.Status, existing.Item.ConflictsWith, false));
            }

            var conflicts = _memory.Values.Select(m => m.Item).Where(m => MemoryConflicts.Contradicts(item, m)).ToList();
            foreach (var other in conflicts)
            {
                _memory[other.Write.Id] = (other with
                {
                    Status = MemoryStatuses.Conflict,
                    ConflictsWith = [.. other.ConflictsWith.Append(item.Write.Id).Distinct(StringComparer.Ordinal)],
                }, _memory[other.Write.Id].Embedding);
            }

            var stored = conflicts.Count == 0
                ? item
                : item with { Status = MemoryStatuses.Conflict, ConflictsWith = [.. conflicts.Select(c => c.Write.Id)] };
            _memory[item.Write.Id] = (stored, embedding.ToArray());
            return Task.FromResult(new MemoryReceipt(stored.Write.Id, stored.Write.Kind, stored.Status, stored.ConflictsWith, true));
        }
    }

    /// <summary>
    /// The same fusion as <see cref="PostgresMemoryStore.SearchAsync"/> (three ranked lists, reciprocal rank, k = 60), with
    /// shared words (three letters or more) standing in for PostgreSQL's full text. Rankings can differ from PostgreSQL's
    /// in detail; the filters (scope, kind, status, expiry, shared entities) are the same.
    /// </summary>
    public Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryQuery query, ReadOnlyMemory<float> embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var vector = embedding.ToArray();
        var words = Words(query.Text);
        List<(MemoryItem Item, float[] Embedding)> candidates;
        lock (_lock)
        {
            candidates = [.. _memory.Values.Where(m =>
                m.Item.Write.Scope == query.Scope && query.Kinds.Contains(m.Item.Write.Kind)
                && m.Item.Status == MemoryStatuses.InUse && (m.Item.ExpiresAt is null || m.Item.ExpiresAt > query.AsOf))];
        }

        static IEnumerable<(string Id, int Rank)> Ranked<T>(IEnumerable<(MemoryItem Item, T Key)> scored) => scored
            .OrderByDescending(s => s.Key).ThenByDescending(s => s.Item.Write.DecidedAt).ThenBy(s => s.Item.Write.Id, StringComparer.Ordinal)
            .Take(PostgresMemoryStore.CandidatesPerList)
            .Select((s, i) => (s.Item.Write.Id, i + 1));

        var semantic = Ranked(candidates.Select(c => (c.Item, c.Embedding.Zip(vector, (a, b) => a * b).Sum())));
        var keyword = Ranked(candidates.Select(c => (c.Item, Words(c.Item.Write.Text).Intersect(words, StringComparer.Ordinal).Count())).Where(c => c.Item2 > 0));
        var entity = Ranked(candidates.Select(c => (c.Item, c.Item.Write.Entities.Intersect(query.Entities, StringComparer.Ordinal).Count())).Where(c => c.Item2 > 0));
        var items = candidates.ToDictionary(c => c.Item.Write.Id, c => c.Item, StringComparer.Ordinal);

        IReadOnlyList<MemoryHit> hits = [.. semantic.Concat(keyword).Concat(entity)
            .GroupBy(r => r.Id, StringComparer.Ordinal)
            .Select(g => new MemoryHit(items[g.Key], g.Sum(r => 1.0 / (PostgresMemoryStore.RrfK + r.Rank)),
                [.. items[g.Key].Write.Entities.Intersect(query.Entities, StringComparer.Ordinal)]))
            .Where(h => !query.SharedEntityOnly || h.SharedEntities.Count > 0)
            .OrderByDescending(h => h.Score).ThenByDescending(h => h.Item.Write.DecidedAt).ThenBy(h => h.Item.Write.Id, StringComparer.Ordinal)
            .Take(query.Limit)];
        return Task.FromResult(hits);
    }

    private static HashSet<string> Words(string text) =>
        [.. System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), "[^a-z0-9]+").Where(w => w.Length >= 3)];

    public Task<MemoryStatusReceipt> ChangeStatusAsync(MemoryStatusChange change, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Status is not (MemoryStatuses.InUse or MemoryStatuses.NotInUse))
        {
            throw new MemoryChangeRefusedException($"A person sets '{MemoryStatuses.InUse}' or '{MemoryStatuses.NotInUse}', not '{change.Status}'.");
        }

        lock (_lock)
        {
            if (!_memory.TryGetValue(change.ItemId, out var stored) || stored.Item.Write.Scope != change.Scope)
            {
                throw new MemoryChangeRefusedException($"No memory item '{change.ItemId}' in scope '{change.Scope}'.", unknownItem: true);
            }

            var item = stored.Item;
            if (change.Status == MemoryStatuses.InUse)
            {
                var found = _memory.Values.Select(m => m.Item).Where(m => MemoryConflicts.Contradicts(item, m))
                    .Select(m => m.Write.Id).Order(StringComparer.Ordinal).ToList();
                if (found.Count > 0)
                {
                    throw new MemoryChangeRefusedException(MemoryConflicts.StillContradicts(change.ItemId, found));
                }
            }

            _memory[change.ItemId] = (item with
            {
                Status = change.Status,
                LastChange = new MemoryStatusNote(change.Status, change.Actor, change.Reason, at),
            }, stored.Embedding);
            return Task.FromResult(new MemoryStatusReceipt(change.ItemId, item.Write.Kind, item.Write.InvestigationId, item.Status, change.Status));
        }
    }

    Task<IReadOnlyList<MemoryItem>> IMemoryStore.ListAsync(string scope, string? kind, int limit, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<MemoryItem>>([.. _memory.Values.Select(m => m.Item)
                .Where(m => m.Write.Scope == scope && (kind is null || m.Write.Kind == kind))
                .OrderByDescending(m => m.Write.DecidedAt).ThenBy(m => m.Write.Id, StringComparer.Ordinal).Take(Math.Max(limit, 0))]);
        }
    }
}
