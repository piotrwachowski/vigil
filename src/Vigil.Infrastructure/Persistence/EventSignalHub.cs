using System.Collections.Concurrent;
using System.Threading.Channels;
using Vigil.Contracts.Persistence;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// Fans "new events" signals out to subscribers. Each subscriber has a one-slot channel: signals coalesce, so a slow
/// subscriber costs one pending signal, never a queue (back-pressure lives in the subscriber, which re-reads the log at
/// its own pace).
/// </summary>
public sealed class EventSignalHub : IEventNotifications
{
    private readonly ConcurrentDictionary<Subscription, string?> _subscriptions = new();

    public int SubscriberCount => _subscriptions.Count;

    public IEventSubscription Subscribe(string? investigationId)
    {
        var subscription = new Subscription(this);
        _subscriptions[subscription] = investigationId;
        return subscription;
    }

    /// <summary>Signals the subscribers of <paramref name="investigationId"/> and those of every investigation.</summary>
    public void Publish(string investigationId)
    {
        foreach (var (subscription, filter) in _subscriptions)
        {
            if (filter is null || string.Equals(filter, investigationId, StringComparison.Ordinal))
            {
                subscription.Signal();
            }
        }
    }

    /// <summary>Signals everyone, e.g. after the listener reconnected and may have missed notifications.</summary>
    public void PublishAll()
    {
        foreach (var subscription in _subscriptions.Keys)
        {
            subscription.Signal();
        }
    }

    private sealed class Subscription(EventSignalHub hub) : IEventSubscription
    {
        private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

        public void Signal() => _signals.Writer.TryWrite(true);

        public async ValueTask<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (_signals.Reader.TryRead(out _))
            {
                return true;
            }

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(timeout);
            try
            {
                await _signals.Reader.ReadAsync(timer.Token);
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        public void Dispose() => hub._subscriptions.TryRemove(this, out _);
    }
}
