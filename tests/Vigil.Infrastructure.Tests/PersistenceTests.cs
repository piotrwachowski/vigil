using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;
using Vigil.Infrastructure.Persistence;

namespace Vigil.Infrastructure.Tests;

/// <summary>The PostgreSQL stores (Testcontainers PostgreSQL 18 with pgvector).</summary>
public sealed class PersistenceTests(PostgresFixture db)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Migrations_apply_from_an_empty_database()
    {
        await using var scope = db.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<VigilDbContext>();

        (await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
        (await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken))
            .Should().BeEquivalentTo(context.Database.GetMigrations());
        (await context.InvestigationEvents.CountAsync(e => e.InvestigationId == "nobody", TestContext.Current.CancellationToken))
            .Should().Be(0, "the tables exist");
    }

    [Fact]
    public async Task Appending_the_same_event_twice_stores_it_once()
    {
        var log = db.Get<IEventLog>();
        var investigation = NewId();
        var e = Event(investigation, "evt-1");

        await log.AppendAsync([e], TestContext.Current.CancellationToken);
        await log.AppendAsync([e, Event(investigation, "evt-2")], TestContext.Current.CancellationToken);

        var stored = await log.ReadAsync(investigation, cancellationToken: TestContext.Current.CancellationToken);
        stored.Select(s => s.Event.EventId).Should().Equal("evt-1", "evt-2");
        stored[1].Seq.Should().BeGreaterThan(stored[0].Seq);
        // Payloads are jsonb (normalized JSON): compare semantically.
        stored[0].Event.Should().Be(e with { Payload = stored[0].Event.Payload });
        System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(stored[0].Event.Payload), System.Text.Json.Nodes.JsonNode.Parse(e.Payload)).Should().BeTrue();
    }

    [Fact]
    public async Task Seq_is_strictly_increasing_and_a_concurrent_reader_never_misses_an_event()
    {
        const int Writers = 8;
        const int EventsPerWriter = 40;
        var log = db.Get<IEventLog>();
        var investigation = NewId();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromMinutes(1));

        // The reader resumes after the last seq it saw, exactly like an SSE client with Last-Event-ID.
        var seen = new List<long>();
        var writersDone = false;
        var reader = Task.Run(async () =>
        {
            long last = 0;
            while (true)
            {
                var done = Volatile.Read(ref writersDone);
                foreach (var stored in await log.ReadAsync(investigation, last, cancellationToken: cancellation.Token))
                {
                    seen.Add(stored.Seq);
                    last = stored.Seq;
                }

                if (done)
                {
                    return;
                }
            }
        }, cancellation.Token);

        await Task.WhenAll(Enumerable.Range(0, Writers).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; i < EventsPerWriter; i++)
            {
                await log.AppendAsync([Event(investigation, $"w{writer}-e{i}")], cancellation.Token);
            }
        }, cancellation.Token)));
        Volatile.Write(ref writersDone, true);
        await reader;

        var all = await log.ReadAsync(investigation, cancellationToken: cancellation.Token);
        all.Should().HaveCount(Writers * EventsPerWriter);
        all.Select(s => s.Seq).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        seen.Should().Equal(all.Select(s => s.Seq), "a reader resuming after its last seq must see every event exactly once");
    }

    [Fact]
    public async Task Artifacts_context_packets_and_registrations_are_idempotent()
    {
        var investigation = NewId();
        var investigations = db.Get<IInvestigationStore>();
        var artifacts = db.Get<IArtifactStore>();
        var packets = db.Get<IContextPacketStore>();

        var record = new InvestigationRecord(investigation, "suspicious-laptop", "EDR alert", Now);
        (await investigations.RegisterAsync(record, TestContext.Current.CancellationToken)).Should().BeTrue();
        (await investigations.RegisterAsync(record, TestContext.Current.CancellationToken)).Should().BeTrue("a retried registration is the same one");
        (await investigations.RegisterAsync(record with { StartedAt = Now.AddTicks(3) }, TestContext.Current.CancellationToken))
            .Should().BeTrue("PostgreSQL keeps microseconds; the retry's start is the same to the microsecond");

        // Another investigation under the same id is refused, and the record stays.
        (await investigations.RegisterAsync(record with { Alert = "changed" }, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await investigations.RegisterAsync(record with { StartedAt = Now.AddDays(40) }, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await investigations.GetAsync(investigation, TestContext.Current.CancellationToken)).Should().Be(record);

        var artifact = new Artifact($"{investigation}/ev-net-001", investigation, ArtifactKinds.Evidence, "query_network_connections", Now,
            """{"id":"ev-net-001"}""", "abc", "Vigil.Tools.QueryNetworkConnections", "1 connection");
        await artifacts.PutAsync(artifact, TestContext.Current.CancellationToken);
        await artifacts.PutAsync(artifact with { Summary = "changed" }, TestContext.Current.CancellationToken);
        (await artifacts.ListAsync(investigation, [ArtifactKinds.Evidence], TestContext.Current.CancellationToken))
            .Should().ContainSingle().Which.Should().Be(artifact, "artifact content is stored verbatim (hash integrity)");
        (await artifacts.ListAsync(investigation, [ArtifactKinds.Finding], TestContext.Current.CancellationToken)).Should().BeEmpty();

        var packet = new ContextPacket($"{investigation}/ctx-1", investigation, "threat_intel", investigation, "<context/>", "hash", 3,
            [artifact.Ref], Now);
        await packets.SaveAsync(packet, TestContext.Current.CancellationToken);
        await packets.SaveAsync(packet with { Text = "changed" }, TestContext.Current.CancellationToken);
        var stored = (await packets.ListAsync(investigation, TestContext.Current.CancellationToken)).Should().ContainSingle().Subject;
        stored.Text.Should().Be("<context/>");
        stored.Sources.Should().Equal(artifact.Ref);
    }

    [Fact]
    public async Task Agent_definitions_are_published_once_per_instructions_version()
    {
        var store = db.Get<IAgentDefinitionStore>();
        var spec = new AgentSpec("probe_agent", "d", "specialist", "# Probe (probe_agent)", "v1", [], [], AgentPlacement.ChildWorkflow, 3,
            ContextPolicy.TaskOnly());

        await store.PublishAsync([spec], Now, TestContext.Current.CancellationToken);
        await store.PublishAsync([spec], Now.AddMinutes(1), TestContext.Current.CancellationToken);
        await store.PublishAsync([spec with { InstructionsVersion = "v2" }], Now.AddMinutes(2), TestContext.Current.CancellationToken);

        var published = (await store.ListAsync(TestContext.Current.CancellationToken)).Where(s => s.Name == "probe_agent").ToList();
        published.Select(s => s.InstructionsVersion).Should().Equal("v2", "v1");
        published[1].Tools.Should().BeEmpty();
    }

    private static string NewId() => $"inv-{Guid.NewGuid():N}";

    private static InvestigationEvent Event(string investigation, string id) =>
        new(id, investigation, EventTypes.RunStarted, "test", Now, """{"agent":"x"}""", "wf-1");
}
