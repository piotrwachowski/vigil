using System.Net.ServerSentEvents;
using Vigil.Api.Investigations;
using Vigil.Api.Tests.Support;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Projections;
using Vigil.Simulation.Scenarios;

namespace Vigil.Api.Tests;

/// <summary>
/// SSE: a client that disconnects at seq n and reconnects with <c>Last-Event-ID: n</c> receives exactly
/// n+1… with no gaps and no duplicates; 100 concurrent subscribers each receive the whole log; heartbeats keep an idle
/// stream alive; one code path serves live, resume and replay (the stream ends after <c>INVESTIGATION_COMPLETED</c>).
/// </summary>
public sealed class EventStreamTests(ApiWorld world)
{
    private static readonly TimeSpan StreamTimeout = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task Reconnecting_with_Last_Event_ID_resumes_with_exactly_the_events_after_it()
    {
        var api = new ApiClient(world.Api.ClientFor());
        var id = await StartAsync(api);
        var analyst = new ApiAnalyst(api).AttendAsync(id);

        // First connection: take 15 events, then drop the connection mid-investigation.
        List<EventEnvelope> first = [];
        using (var timeout = Timeout())
        {
            await foreach (var item in api.StreamAsync(id, cancellationToken: timeout.Token))
            {
                if (item.EventType != EventEnvelope.HeartbeatType)
                {
                    first.Add(ApiClient.Envelope(item));
                }

                if (first.Count == 15)
                {
                    break;
                }
            }
        }

        var n = first[^1].Seq;
        var second = await ReadToEndAsync(api, id, lastEventId: n);
        await analyst;

        var log = (await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken)).Select(e => e.Seq).ToList();
        second.Select(e => e.Seq).Should().Equal(log.Where(seq => seq > n), "exactly n+1… with no gaps and no duplicates");
        first.Concat(second).Select(e => e.Seq).Should().Equal(log);
        second[^1].Type.Should().Be(EventTypes.InvestigationCompleted, "the stream ends after the investigation completes");
        second.Select(e => e.EventId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_hundred_concurrent_subscribers_each_receive_the_whole_log()
    {
        var api = new ApiClient(world.Api.ClientFor());
        var id = await StartAsync(api);
        var subscribers = Enumerable.Range(0, 100).Select(_ => ReadToEndAsync(api, id)).ToList();
        await new ApiAnalyst(api).AttendAsync(id);

        var received = await Task.WhenAll(subscribers);

        var log = (await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken)).Select(e => e.Seq).ToList();
        received.Should().HaveCount(100).And.OnlyContain(events => events.Select(e => e.Seq).SequenceEqual(log));
    }

    [Fact]
    public async Task Heartbeats_keep_an_idle_stream_alive_until_events_resume()
    {
        var api = new ApiClient(world.Api.ClientFor());
        var id = await StartAsync(api);
        var waiting = await api.WaitAsync(id, p => p.Pending.Count(t => t.Kind == "approval") == 3);

        List<SseItem<string>> items = [];
        using var timeout = Timeout();
        var approved = false;
        await foreach (var item in api.StreamAsync(id, query: $"?fromSeq={waiting.LastSeq}", cancellationToken: timeout.Token))
        {
            items.Add(item);
            if (!approved && items.Count(i => i.EventType == EventEnvelope.HeartbeatType) == 3)
            {
                // Idle for three heartbeats with nothing else on the stream; now the analyst decides.
                items.Should().OnlyContain(i => i.EventType == EventEnvelope.HeartbeatType && i.EventId == null);
                approved = true;
                foreach (var action in waiting.Actions.Where(a => a.Status == "pending"))
                {
                    (await api.DecideAsync(id, action.Id, ActionDecisions.Approve, "Go.")).EnsureSuccessStatusCode();
                }
            }

            if (item.EventType == EventTypes.HumanDecision)
            {
                break;
            }
        }

        items.Should().Contain(i => i.EventType == EventTypes.HumanDecision && i.EventId != null, "events resumed on the same connection");
        ApiClient.Envelope(items.First(i => i.EventType == EventTypes.HumanDecision)).Seq.Should().BeGreaterThan(waiting.LastSeq);
        await new ApiAnalyst(api).AttendAsync(id);
    }

    [Fact]
    public async Task Resuming_after_the_final_event_ends_at_once_and_replay_from_zero_returns_the_whole_log()
    {
        var api = new ApiClient(world.Api.ClientFor());
        var id = await StartAsync(api);
        var closed = await new ApiAnalyst(api).AttendAsync(id);

        (await ReadToEndAsync(api, id, lastEventId: closed.LastSeq)).Should().BeEmpty();
        var replay = await ReadToEndAsync(api, id, query: "?fromSeq=0");
        replay.Select(e => e.Seq).Should().Equal((await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken)).Select(e => e.Seq));

        // Replay reproduces the read model.
        var folded = replay.Aggregate(InvestigationProjection.Empty(id), (state, e) => InvestigationProjector.Apply(state, new StoredEvent(
            e.Seq, new InvestigationEvent(e.EventId, id, e.Type, e.Actor, e.OccurredAt, e.Payload.GetRawText(), e.WorkflowId), e.RecordedAt)));
        folded.Status.Should().Be(InvestigationStatuses.Closed);
        folded.Decisions.Should().HaveCount(closed.Decisions.Count);
    }

    private static async Task<string> StartAsync(ApiClient api)
    {
        var id = $"inv-sse-{Guid.NewGuid():N}"[..24];
        await api.CreateAsync(new CreateInvestigationRequest(SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert, id));
        return id;
    }

    /// <summary>Every non-heartbeat event until the server ends the stream.</summary>
    private static async Task<List<EventEnvelope>> ReadToEndAsync(ApiClient api, string id, long? lastEventId = null, string? query = null)
    {
        using var timeout = Timeout();
        List<EventEnvelope> events = [];
        await foreach (var item in api.StreamAsync(id, lastEventId, query, timeout.Token))
        {
            if (item.EventType != EventEnvelope.HeartbeatType)
            {
                events.Add(ApiClient.Envelope(item));
            }
        }

        return events;
    }

    private static CancellationTokenSource Timeout()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(StreamTimeout);
        return source;
    }
}
