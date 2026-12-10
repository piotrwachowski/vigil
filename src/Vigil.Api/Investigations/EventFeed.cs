using System.Collections.Concurrent;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;

namespace Vigil.Api.Investigations;

/// <summary>
/// One investigation's events as Server-Sent Events: the same code path serves live view, reconnect and replay.
/// <para>
/// Fan-out: every investigation that has subscribers gets one shared, in-memory <see cref="Tail"/> of its log. On an
/// append signal (<c>LISTEN/NOTIFY</c>) the first subscriber to look reads the new events from the database once; the
/// others find them in the tail. So a hundred clients on one investigation cost one query per append, not a hundred,
/// and do not exhaust PostgreSQL's connections. The tail is dropped with its last subscriber.
/// </para>
/// <para>
/// Back-pressure is pull-based: each subscriber walks the tail at its own pace, a page at a time, and a waiting
/// subscriber holds one coalesced signal, never a queue. An idle stream sends a heartbeat (and re-reads, in case a
/// notification was lost). The stream ends after <c>INVESTIGATION_COMPLETED</c>.
/// </para>
/// </summary>
public sealed class EventFeed(IEventLog log, IEventNotifications notifications, TimeProvider time, IConfiguration configuration)
{
    public const int PageSize = 200;
    public static readonly TimeSpan ReconnectAfter = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Tail> _tails = new(StringComparer.Ordinal);

    /// <summary>Investigations with an active tail (subscribers right now).</summary>
    public int ActiveTails => _tails.Count;

    private TimeSpan Heartbeat => TimeSpan.FromSeconds(configuration.GetValue("Vigil:Stream:HeartbeatSeconds", 15.0));

    public async IAsyncEnumerable<SseItem<EventEnvelope>> ReadAsync(
        string investigationId, long afterSeq, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Subscribe before the first read: an append between the read and the wait still wakes this stream.
        using var subscription = notifications.Subscribe(investigationId);
        var tail = Acquire(investigationId);
        try
        {
            var last = afterSeq;
            var first = true;
            while (!cancellationToken.IsCancellationRequested)
            {
                var page = await tail.AfterAsync(last, PageSize, cancellationToken);
                foreach (var stored in page)
                {
                    last = stored.Seq;
                    yield return new SseItem<EventEnvelope>(EventEnvelope.From(stored), stored.Event.Type)
                    {
                        EventId = stored.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ReconnectionInterval = first ? ReconnectAfter : null,
                    };
                    first = false;
                    if (stored.Event.Type == EventTypes.InvestigationCompleted)
                    {
                        yield break;
                    }
                }

                // Resuming at or after the final event: the stream is already complete.
                if (page.Count == 0 && tail.Completed && last >= tail.CompletedSeq)
                {
                    yield break;
                }

                if (page.Count == PageSize)
                {
                    continue;
                }

                if (!await subscription.WaitAsync(Heartbeat, cancellationToken))
                {
                    yield return new SseItem<EventEnvelope>(EventEnvelope.Heartbeat(last, time.GetUtcNow()), EventEnvelope.HeartbeatType)
                    {
                        ReconnectionInterval = first ? ReconnectAfter : null,
                    };
                    first = false;
                }
            }
        }
        finally
        {
            Release(tail);
        }
    }

    /// <summary>The resume point: <c>Last-Event-ID</c> (a reconnecting EventSource) wins over <c>fromSeq</c>.</summary>
    public static long ResumeAfter(string? lastEventId, long? fromSeq) =>
        long.TryParse(lastEventId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq) && seq >= 0
            ? seq
            : Math.Max(0, fromSeq ?? 0);

    private Tail Acquire(string investigationId)
    {
        while (true)
        {
            var tail = _tails.GetOrAdd(investigationId, id => new Tail(log, id));
            if (tail.TryEnter())
            {
                return tail;
            }

            // Lost a race with the last subscriber leaving: the tail is being dropped; take a fresh one.
            _tails.TryRemove(new KeyValuePair<string, Tail>(investigationId, tail));
        }
    }

    private void Release(Tail tail)
    {
        if (tail.Leave())
        {
            _tails.TryRemove(new KeyValuePair<string, Tail>(tail.InvestigationId, tail));
            tail.Dispose();
        }
    }

    /// <summary>The shared, append-only copy of one investigation's log while it has subscribers.</summary>
    private sealed class Tail(IEventLog log, string investigationId) : IDisposable
    {
        private readonly SemaphoreSlim _read = new(1, 1);
        private readonly Lock _subscribers = new();
        private volatile StoredEvent[] _events = [];
        private int _count;
        private bool _closed;

        public string InvestigationId { get; } = investigationId;

        public bool Completed => CompletedSeq > 0;

        public long CompletedSeq { get; private set; }

        public bool TryEnter()
        {
            lock (_subscribers)
            {
                if (_closed)
                {
                    return false;
                }

                _count++;
                return true;
            }
        }

        /// <returns>True when this was the last subscriber (the tail is closed).</returns>
        public bool Leave()
        {
            lock (_subscribers)
            {
                _closed = --_count == 0;
                return _closed;
            }
        }

        /// <summary>
        /// Up to <paramref name="max"/> events after <paramref name="afterSeq"/>. Served from the tail when it has any;
        /// otherwise this subscriber is caught up and reads what the log appended since, under a lock, so concurrent
        /// subscribers woken by the same append share one read (the others find the events in the tail).
        /// </summary>
        public async Task<IReadOnlyList<StoredEvent>> AfterAsync(long afterSeq, int max, CancellationToken cancellationToken)
        {
            var cached = Slice(_events, afterSeq, max);
            if (cached.Count > 0)
            {
                return cached;
            }

            await _read.WaitAsync(cancellationToken);
            try
            {
                cached = Slice(_events, afterSeq, max);
                if (cached.Count > 0)
                {
                    return cached;
                }

                var from = _events.Length == 0 ? 0 : _events[^1].Seq;
                List<StoredEvent> appended = [];
                while (true)
                {
                    var page = await log.ReadAsync(InvestigationId, from, ReadPage, cancellationToken);
                    appended.AddRange(page);
                    if (page.Count < ReadPage)
                    {
                        break;
                    }

                    from = page[^1].Seq;
                }

                if (appended.Count > 0)
                {
                    if (appended.FirstOrDefault(e => e.Event.Type == EventTypes.InvestigationCompleted) is { } done)
                    {
                        CompletedSeq = done.Seq;
                    }

                    _events = [.. _events, .. appended];
                }
            }
            finally
            {
                _read.Release();
            }

            return Slice(_events, afterSeq, max);
        }

        public void Dispose() => _read.Dispose();

        private const int ReadPage = 1_000;

        /// <summary>The events after <paramref name="afterSeq"/> (binary search: the tail is ordered by seq).</summary>
        private static List<StoredEvent> Slice(StoredEvent[] events, long afterSeq, int max)
        {
            int low = 0, high = events.Length;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (events[middle].Seq > afterSeq)
                {
                    high = middle;
                }
                else
                {
                    low = middle + 1;
                }
            }

            return [.. events.Skip(low).Take(max)];
        }
    }
}
