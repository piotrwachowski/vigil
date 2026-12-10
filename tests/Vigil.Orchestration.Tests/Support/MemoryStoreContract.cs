using Vigil.Contracts.Memory;
using Vigil.Simulation.Models;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// What every <see cref="IMemoryStore"/> must do, run against the in-memory store (here) and PostgreSQL
/// (<c>Vigil.Infrastructure.Tests</c>, linked), so the two cannot drift: idempotent writes, the conflict rule, scopes that never see each other.
/// </summary>
public static class MemoryStoreContract
{
    private static readonly DateTimeOffset At = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    public static MemoryItem Lesson(string id, string scope, string? classification, params string[] entities) => new(
        new MemoryWrite(id, scope, MemoryKinds.Lesson, $"inv-{id}", "decision-1", "analyst@vigil.test", $"Alert about {string.Join(", ", entities)}",
            entities, classification, null, $"Lesson {id} on {string.Join(", ", entities)}", "Because.", At),
        MemoryStatuses.InUse, null, At.AddDays(90), HashingEmbeddingGenerator.ModelId, 1024, []);

    public static MemoryItem Case(string id, string scope, string classification, params string[] entities) => new(
        new MemoryWrite(id, scope, MemoryKinds.IncidentCase, $"inv-{id}", "decision-2", "analyst@vigil.test", $"Alert about {string.Join(", ", entities)}",
            entities, classification, "accepted", $"Case {id} on {string.Join(", ", entities)}", "Grounded.", At),
        MemoryStatuses.InUse, At.AddDays(365), null, HashingEmbeddingGenerator.ModelId, 1024, []);

    public static async Task ConflictsAndIdempotencyAsync(IMemoryStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var scope = $"contract-{Guid.NewGuid():N}";
        var embedding = HashingEmbeddingGenerator.Embed("lesson", 1024);

        var first = await store.RecordAsync(Lesson("l1", scope, "false_positive", "ws-admin-3", "192.0.2.80"), embedding, cancellationToken);
        (first.Id, first.Kind, first.Status, first.Created).Should().Be(("l1", MemoryKinds.Lesson, MemoryStatuses.InUse, true));
        first.ConflictsWith.Should().BeEmpty();

        // Not conflicts: same verdict; no shared entity; no verdict named; a case (cases are history, not advice); another scope.
        (await store.RecordAsync(Lesson("l2", scope, "false_positive", "ws-admin-3"), embedding, cancellationToken)).Status.Should().Be(MemoryStatuses.InUse);
        (await store.RecordAsync(Lesson("l3", scope, "true_positive", "laptop-7"), embedding, cancellationToken)).Status.Should().Be(MemoryStatuses.InUse);
        (await store.RecordAsync(Lesson("l4", scope, null, "ws-admin-3"), embedding, cancellationToken)).Status.Should().Be(MemoryStatuses.InUse);
        (await store.RecordAsync(Case("c1", scope, "true_positive", "ws-admin-3"), embedding, cancellationToken)).Status.Should().Be(MemoryStatuses.InUse);
        (await store.RecordAsync(Lesson("o1", scope + "-other", "true_positive", "ws-admin-3"), embedding, cancellationToken)).Status.Should().Be(MemoryStatuses.InUse);

        // A conflict: another verdict on a shared entity. Both lessons that share it are taken out of use.
        var conflict = await store.RecordAsync(Lesson("l5", scope, "true_positive", "192.0.2.80", "ws-admin-3"), embedding, cancellationToken);
        conflict.Status.Should().Be(MemoryStatuses.Conflict);
        conflict.ConflictsWith.Should().BeEquivalentTo(["l1", "l2"]);
        conflict.Created.Should().BeTrue();

        var items = (await store.ListAsync(scope, cancellationToken: cancellationToken)).ToDictionary(i => i.Write.Id, StringComparer.Ordinal);
        items.Keys.Should().BeEquivalentTo(["l1", "l2", "l3", "l4", "l5", "c1"]);
        items["l1"].Status.Should().Be(MemoryStatuses.Conflict);
        items["l1"].ConflictsWith.Should().Equal("l5");
        items["l2"].Status.Should().Be(MemoryStatuses.Conflict);
        items.Where(i => i.Key is "l3" or "l4" or "c1").Should().OnlyContain(i => i.Value.Status == MemoryStatuses.InUse);
        (await store.ListAsync(scope, MemoryKinds.IncidentCase, cancellationToken: cancellationToken)).Select(i => i.Write.Id).Should().Equal("c1");
        var newestFirst = (await store.ListAsync(scope, cancellationToken: cancellationToken)).Select(i => i.Write.Id).ToList();
        (await store.ListAsync(scope, limit: 2, cancellationToken: cancellationToken)).Select(i => i.Write.Id)
            .Should().Equal(newestFirst.Take(2), "a limit keeps the newest items");
        (await store.ListAsync(scope + "-other", cancellationToken: cancellationToken)).Select(i => i.Write.Id).Should().Equal("o1");

        // A retried write changes nothing and reports what is stored.
        var retry = await store.RecordAsync(Lesson("l5", scope, "true_positive", "192.0.2.80", "ws-admin-3"), embedding, cancellationToken);
        retry.Created.Should().BeFalse();
        retry.Status.Should().Be(MemoryStatuses.Conflict);
        (await store.ListAsync(scope, cancellationToken: cancellationToken)).Should().HaveCount(6);

        // A lesson in conflict is out of use, so a later contradiction does not involve it.
        var later = await store.RecordAsync(Lesson("l6", scope, "false_positive", "192.0.2.80"), embedding, cancellationToken);
        later.Status.Should().Be(MemoryStatuses.InUse, "l1 and l5 share 192.0.2.80 but are already in conflict");
    }

    /// <summary>The search: scope, kind, status, expiry and shared-entity filters, the limit, and entity matches ranked first.</summary>
    public static async Task SearchAsync(IMemoryStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var scope = $"search-{Guid.NewGuid():N}";
        async Task Record(MemoryItem item) =>
            await store.RecordAsync(item, HashingEmbeddingGenerator.Embed(item.Write.Text, 1024), cancellationToken);

        await Record(Lesson("s-l1", scope, "true_positive", "laptop-7", "j.doe"));
        await Record(Case("s-c1", scope, "true_positive", "laptop-7"));
        await Record(Lesson("s-l2", scope, "false_positive", "ws-admin-3"));
        await Record(Case("s-c2", scope, "true_positive", "laptop-7") with { ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1) });
        await Record(Lesson("s-l3", scope, null, "laptop-7") with { Status = MemoryStatuses.NotInUse });
        await Record(Lesson("s-o1", scope + "-other", "true_positive", "laptop-7"));

        const string Text = "Beacon from LAPTOP-7 for user j.doe";
        MemoryQuery Query(IReadOnlyList<string> kinds, bool shared, int limit) =>
            new(scope, Text, ["laptop-7", "j.doe"], kinds, shared, limit, DateTimeOffset.UtcNow);

        var all = await store.SearchAsync(Query(MemoryKinds.All, false, 10), HashingEmbeddingGenerator.Embed(Text, 1024), cancellationToken);
        all.Select(h => h.Item.Write.Id).Should().BeEquivalentTo(["s-l1", "s-c1", "s-l2"], "in use, not expired, this scope only");
        all.Select(h => h.Item.Write.Id).Take(2).Should().BeEquivalentTo(["s-l1", "s-c1"], "items sharing entities rank first");
        all.Should().BeInDescendingOrder(h => h.Score);
        all.Single(h => h.Item.Write.Id == "s-c1").SharedEntities.Should().Equal("laptop-7");
        all.Single(h => h.Item.Write.Id == "s-l2").SharedEntities.Should().BeEmpty();

        var shared = await store.SearchAsync(Query(MemoryKinds.All, true, 10), HashingEmbeddingGenerator.Embed(Text, 1024), cancellationToken);
        shared.Select(h => h.Item.Write.Id).Should().BeEquivalentTo(["s-l1", "s-c1"]);

        var lessons = await store.SearchAsync(Query([MemoryKinds.Lesson], true, 10), HashingEmbeddingGenerator.Embed(Text, 1024), cancellationToken);
        lessons.Select(h => h.Item.Write.Id).Should().Equal("s-l1");

        (await store.SearchAsync(Query(MemoryKinds.All, false, 1), HashingEmbeddingGenerator.Embed(Text, 1024), cancellationToken))
            .Should().ContainSingle().Which.Item.Write.Id.Should().BeOneOf("s-l1", "s-c1");
    }

    /// <summary>Status changes by a person: recorded with who, why and when; a lesson goes back in use only once nothing in use contradicts it.</summary>
    public static async Task StatusChangesAsync(IMemoryStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var scope = $"status-{Guid.NewGuid():N}";
        var at = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var embedding = HashingEmbeddingGenerator.Embed("status", 1024);
        await store.RecordAsync(Lesson("t-a", scope, "false_positive", "ws-admin-3"), embedding, cancellationToken);
        await store.RecordAsync(Lesson("t-b", scope, "true_positive", "ws-admin-3"), embedding, cancellationToken);
        MemoryStatusChange Change(string id, string status, string? inScope = null) =>
            new(id, inScope ?? scope, status, "lead@soc.example", $"Settling {id}.");

        (await FluentActions.Awaiting(() => store.ChangeStatusAsync(Change("t-missing", MemoryStatuses.NotInUse), at, cancellationToken))
            .Should().ThrowAsync<MemoryChangeRefusedException>()).Which.UnknownItem.Should().BeTrue();
        (await FluentActions.Awaiting(() => store.ChangeStatusAsync(Change("t-a", MemoryStatuses.NotInUse, scope + "-other"), at, cancellationToken))
            .Should().ThrowAsync<MemoryChangeRefusedException>()).Which.UnknownItem.Should().BeTrue("an item is found only in its own scope");
        await FluentActions.Awaiting(() => store.ChangeStatusAsync(Change("t-a", MemoryStatuses.Conflict), at, cancellationToken))
            .Should().ThrowAsync<MemoryChangeRefusedException>().WithMessage("*not 'conflict'*");

        // Both are in conflict. Putting one back while the other is out of use works; putting the other back is refused.
        var receipt = await store.ChangeStatusAsync(Change("t-b", MemoryStatuses.NotInUse), at, cancellationToken);
        (receipt.Kind, receipt.InvestigationId, receipt.Previous, receipt.Status).Should().Be(
            (MemoryKinds.Lesson, "inv-t-b", MemoryStatuses.Conflict, MemoryStatuses.NotInUse));
        (await store.ChangeStatusAsync(Change("t-a", MemoryStatuses.InUse), at, cancellationToken)).Status.Should().Be(MemoryStatuses.InUse);
        (await FluentActions.Awaiting(() => store.ChangeStatusAsync(Change("t-b", MemoryStatuses.InUse), at, cancellationToken))
            .Should().ThrowAsync<MemoryChangeRefusedException>()).Which.Message.Should().Contain("contradicts 't-a' in use");

        var items = (await store.ListAsync(scope, cancellationToken: cancellationToken)).ToDictionary(i => i.Write.Id, StringComparer.Ordinal);
        items["t-a"].Status.Should().Be(MemoryStatuses.InUse);
        items["t-a"].LastChange.Should().Be(new MemoryStatusNote(MemoryStatuses.InUse, "lead@soc.example", "Settling t-a.", at));
        items["t-b"].Status.Should().Be(MemoryStatuses.NotInUse);
        items["t-b"].LastChange!.Status.Should().Be(MemoryStatuses.NotInUse);

        var hits = await store.SearchAsync(
            new MemoryQuery(scope, "ws-admin-3", ["ws-admin-3"], MemoryKinds.All, false, 10, at), embedding, cancellationToken);
        hits.Select(h => h.Item.Write.Id).Should().Equal(["t-a"], "an item out of use is never retrieved");
    }
}
