using System.Net;
using System.Text.Json;
using Vigil.Api.Investigations;
using Vigil.Api.Tests.Support;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Projections;
using Vigil.Simulation.Scenarios;

namespace Vigil.Api.Tests;

/// <summary>
/// Two API instances on the same PostgreSQL and Temporal, as two replicas behind a load balancer: an investigation started on
/// one is streamed and decided on the other; the same decision sent with one Idempotency-Key to both counts once, and the key
/// reused for another decision is refused on either; both instances serve the same read model.
/// </summary>
public sealed class ReplicaApiTests(ApiWorld world)
{
    private const string Alice = "alice@soc.example";

    [Fact]
    public async Task An_investigation_started_on_one_instance_is_streamed_and_decided_on_the_other()
    {
        // Each API instance has a pool of its own; the database must have room for both next to the worker's.
        await using (var command = world.Database.CreateCommand("SHOW max_connections"))
        {
            (await command.ExecuteScalarAsync(TestContext.Current.CancellationToken)).Should().Be(ApiWorld.MaxConnections.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        await using var other = new ApiHost(world.ConnectionString, world.Temporal.Client.Connection.Options.TargetHost!, world.TaskQueue);
        var a = new ApiClient(world.Api.ClientFor(Alice));
        var b = new ApiClient(other.ClientFor(Alice));
        var id = $"inv-replica-{Guid.NewGuid():N}";
        var request = new CreateInvestigationRequest(SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert, id);

        var ticket = await a.CreateAsync(request);
        (await b.CreateAsync(request)).Should().Be(ticket, "the other instance returns the same investigation");
        using var streamTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var streamed = ReadToEndAsync(b, id, streamTimeout.Token);

        await b.WaitAsync(id, p => p.Pending.Count(t => t.Kind == "approval") == 3);
        var key = Guid.NewGuid().ToString();
        var receipts = await Task.WhenAll(new[] { a, b }.Select(async api =>
        {
            using var response = await api.DecideAsync(id, "action-1", ActionDecisions.Approve, "Contain the beaconing host.", key);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            return (await response.Content.ReadFromJsonAsync<DecisionReceipt>(ApiClient.Json, TestContext.Current.CancellationToken))!;
        }));
        receipts.Should().AllBeEquivalentTo(new DecisionReceipt("decision-1", "action-1", "isolate_host LAPTOP-7: Approved"),
            "both instances return the receipt of the one decision");

        foreach (var api in new[] { a, b })
        {
            using var reused = await api.DecideAsync(id, "action-2", ActionDecisions.Approve, "Disable the account.", key);
            reused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "the key is known to every instance");
            using var again = await api.DecideAsync(id, "action-1", ActionDecisions.Reject, "Again.");
            again.StatusCode.Should().Be(HttpStatusCode.Conflict, "the action is decided for every instance");
        }

        (await b.DecideAsync(id, "action-2", ActionDecisions.Reject, "Reset the password instead.")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await a.DecideAsync(id, "action-3", ActionDecisions.Approve, "Block the C2 address.")).StatusCode.Should().Be(HttpStatusCode.OK);
        await a.WaitAsync(id, p => p.Status == InvestigationStatuses.AwaitingReview);
        (await b.ReviewAsync(id, ReviewVerdicts.Accept, "Grounded and complete.")).StatusCode.Should().Be(HttpStatusCode.OK);

        var closed = await a.WaitAsync(id, p => p.Status == InvestigationStatuses.Closed);
        closed.Disposition.Should().Be("Accepted");
        closed.Decisions.Should().HaveCount(4, "three action decisions and the review, each once");
        closed.Actions.Select(a => (a.Id, a.Status)).Should().Equal(("action-1", "executed"), ("action-2", "rejected"), ("action-3", "executed"));

        // The stream from the other instance carried the whole log, in order, once.
        var log = await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken);
        (await streamed).Select(e => e.Seq).Should().Equal(log.Select(e => e.Seq));
        log.Count(e => e.Event.Type == EventTypes.HumanDecision)
            .Should().Be(4, "the decision sent to both instances is recorded once");

        // Both instances serve the read model rebuilt from the full log.
        var rebuilt = Serialize(InvestigationProjector.Fold(id, log));
        Serialize((await a.GetAsync(id))!).Should().Be(rebuilt);
        Serialize((await b.GetAsync(id))!).Should().Be(rebuilt);
    }

    private static async Task<List<EventEnvelope>> ReadToEndAsync(ApiClient api, string id, CancellationToken cancellationToken)
    {
        List<EventEnvelope> events = [];
        await foreach (var item in api.StreamAsync(id, cancellationToken: cancellationToken))
        {
            if (item.EventType != EventEnvelope.HeartbeatType)
            {
                events.Add(ApiClient.Envelope(item));
            }
        }

        return events;
    }

    private static string Serialize(InvestigationProjection projection) => JsonSerializer.Serialize(projection, ApiClient.Json);
}
