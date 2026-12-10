using System.Globalization;
using Npgsql;
using Vigil.Contracts.Memory;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Memory;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Models;

namespace Vigil.Infrastructure.Tests;

/// <summary>
/// Retrieval quality of persistent memory on PostgreSQL + pgvector: on the labelled set, every relevant item is
/// in the top 5 with the deterministic embedder (a regression check on the hybrid fusion; the live evals measure the same
/// set with the real model); and the HNSW index returns what exact search returns.
/// </summary>
public sealed class MemoryRetrievalTests(PostgresFixture db, ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task On_the_labelled_set_every_relevant_item_is_in_the_top_five()
    {
        var store = db.Get<IMemoryStore>();
        var scope = $"retrieval-{Guid.NewGuid():N}";
        foreach (var item in MemoryRetrievalSet.Items(scope))
        {
            await store.RecordAsync(item, HashingEmbeddingGenerator.Embed(item.Write.Text, 1024), Ct);
        }

        List<double> reciprocalRanks = [];
        foreach (var query in MemoryRetrievalSet.Queries)
        {
            var hits = await store.SearchAsync(
                new MemoryQuery(scope, query.Text, MemoryRecords.Entities(query.Text, []), MemoryKinds.All, false, 5, DateTimeOffset.UtcNow),
                HashingEmbeddingGenerator.Embed(query.Text, 1024), Ct);
            var retrieved = hits.Select(h => h.Item.Write.Id).ToList();
            output.WriteLine($"{query.Name}: {string.Join(", ", retrieved)}");

            MemoryRetrievalSet.RecallAt(5, retrieved, query.Relevant).Should().Be(1, $"{query.Name} retrieved {string.Join(", ", retrieved)}");
            reciprocalRanks.Add(MemoryRetrievalSet.ReciprocalRank(retrieved, query.Relevant));
        }

        output.WriteLine($"MRR {reciprocalRanks.Average().ToString("0.00", CultureInfo.InvariantCulture)}");
        reciprocalRanks.Should().OnlyContain(rr => rr == 1, "a relevant item comes first for every query");
    }

    [Fact]
    public async Task The_hnsw_index_returns_what_exact_search_returns()
    {
        var store = db.Get<IMemoryStore>();
        var scope = $"hnsw-{Guid.NewGuid():N}";
        var random = new Random(20261207);
        for (var i = 0; i < 300; i++)
        {
            var item = MemoryStoreContract.Case($"{scope}-v{i}", scope, "true_positive", $"host-{i}");
            await store.RecordAsync(item, Normalized(random), Ct);
        }

        // Approximate: the planner may serve a small, filtered query from the scope index plus a sort; switching off
        // sequential scans and sorts leaves the HNSW index scan as the only plan, and the plan check proves it ran.
        const string Hnsw = "SET LOCAL enable_seqscan = off; SET LOCAL enable_sort = off; SET LOCAL hnsw.iterative_scan = strict_order";
        const string Exact = "SET LOCAL enable_indexscan = off; SET LOCAL enable_bitmapscan = off";
        var dataSource = db.Get<NpgsqlDataSource>();
        List<double> recalls = [];
        string plan = string.Empty;
        for (var q = 0; q < 10; q++)
        {
            var query = PostgresMemoryStore.VectorText(Normalized(random));
            var exact = await NearestAsync(dataSource, scope, query, Exact);
            var approximate = await NearestAsync(dataSource, scope, query, Hnsw);
            plan = string.Join(" | ", await NearestAsync(dataSource, scope, query, Hnsw, explain: true));
            recalls.Add((double)approximate.Intersect(exact).Count() / exact.Count);
        }

        output.WriteLine($"recall@10 {recalls.Average().ToString("0.000", CultureInfo.InvariantCulture)}; plan: {plan}");
        plan.Should().Contain("Index Scan using \"IX_memory_items_embedding\"", "the approximate run used the HNSW index");
        recalls.Average().Should().BeGreaterThanOrEqualTo(0.95, "pgvector's HNSW with its defaults is near-exact at this size");
    }

    private static float[] Normalized(Random random)
    {
        var vector = Enumerable.Range(0, 1024).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
        var norm = MathF.Sqrt(vector.Sum(x => x * x));
        return [.. vector.Select(x => x / norm)];
    }

    private static async Task<List<string>> NearestAsync(NpgsqlDataSource dataSource, string scope, string query, string settings, bool explain = false)
    {
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        foreach (var setting in settings.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await using var set = new NpgsqlCommand(setting, connection, transaction);
            await set.ExecuteNonQueryAsync(Ct);
        }

        await using var command = new NpgsqlCommand(
            $"{(explain ? "EXPLAIN " : string.Empty)}SELECT id FROM memory_items WHERE scope = $1 ORDER BY embedding <=> $2::vector LIMIT 10",
            connection, transaction);
        command.Parameters.Add(new() { Value = scope });
        command.Parameters.Add(new() { Value = query });
        List<string> rows = [];
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0).Trim());
        }

        return rows;
    }
}
