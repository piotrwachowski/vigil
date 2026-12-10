using System.Collections.Concurrent;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;

namespace Vigil.Api.Tests.Support;

/// <summary>
/// The worker's event log, noting on the host clock when each append committed (the moment the store returned). Latency
/// measurements compare client receive times against these, so they never mix the host's and the database's clocks
/// (the database runs in a Docker VM whose clock drifts by up to a second).
/// </summary>
public sealed class TimedEventLog(IEventLog inner) : IEventLog
{
    public ConcurrentDictionary<string, DateTimeOffset> CommittedAt { get; } = new(StringComparer.Ordinal);

    public async Task AppendAsync(IReadOnlyList<InvestigationEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        await inner.AppendAsync(events, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var e in events)
        {
            CommittedAt.TryAdd(e.EventId, now);
        }
    }

    public Task<IReadOnlyList<StoredEvent>> ReadAsync(string investigationId, long afterSeq = 0, int limit = int.MaxValue, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(investigationId, afterSeq, limit, cancellationToken);

    public Task<IReadOnlyList<StoredEvent>> ReadAllAsync(long afterSeq, int limit, CancellationToken cancellationToken = default) =>
        inner.ReadAllAsync(afterSeq, limit, cancellationToken);
}
