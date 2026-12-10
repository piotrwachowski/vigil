using Npgsql;
using Vigil.Contracts.Memory;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Models;

namespace Vigil.Infrastructure.Tests;

/// <summary>
/// Persistent memory in PostgreSQL with pgvector: the migration creates the extension, the vector column
/// and its indexes; the store meets the same contract as the in-memory store (idempotent writes, the conflict rule,
/// scopes); a vector of the wrong size is refused.
/// </summary>
public sealed class MemoryStoreTests(PostgresFixture db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_migration_creates_the_vector_column_and_its_hnsw_gin_and_full_text_indexes()
    {
        var dataSource = db.Get<NpgsqlDataSource>();
        await using var columns = dataSource.CreateCommand(
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'memory_items'::regclass AND attname = 'embedding'");
        (await columns.ExecuteScalarAsync(Ct)).Should().Be("vector(1024)");

        await using var indexes = dataSource.CreateCommand("SELECT indexdef FROM pg_indexes WHERE tablename = 'memory_items' ORDER BY indexname");
        List<string> definitions = [];
        await using (var reader = await indexes.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                definitions.Add(reader.GetString(0));
            }
        }

        definitions.Should().Contain(d => d.Contains("USING hnsw (embedding vector_cosine_ops)", StringComparison.Ordinal))
            .And.Contain(d => d.Contains("USING gin (entities)", StringComparison.Ordinal))
            .And.Contain(d => d.Contains("USING gin (search)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_store_meets_the_memory_contract() =>
        await MemoryStoreContract.ConflictsAndIdempotencyAsync(db.Get<IMemoryStore>(), Ct);

    [Fact]
    public async Task The_hybrid_search_meets_the_memory_contract() =>
        await MemoryStoreContract.SearchAsync(db.Get<IMemoryStore>(), Ct);

    [Fact]
    public async Task Status_changes_meet_the_memory_contract() =>
        await MemoryStoreContract.StatusChangesAsync(db.Get<IMemoryStore>(), Ct);

    [Fact]
    public async Task Items_read_back_as_written_and_the_full_text_column_follows_the_text()
    {
        var store = db.Get<IMemoryStore>();
        var scope = $"read-{Guid.NewGuid():N}";
        var item = MemoryStoreContract.Case("c-read", scope, "true_positive", "laptop-51", "198.51.100.201");
        await store.RecordAsync(item, HashingEmbeddingGenerator.Embed(item.Write.Text, 1024), Ct);

        var read = (await store.ListAsync(scope, cancellationToken: Ct)).Should().ContainSingle().Subject;
        read.Should().BeEquivalentTo(item);

        await using var search = db.Get<NpgsqlDataSource>().CreateCommand(
            "SELECT count(*) FROM memory_items WHERE scope = $1 AND search @@ plainto_tsquery('english', 'cases')");
        search.Parameters.Add(new() { Value = scope });
        (await search.ExecuteScalarAsync(Ct)).Should().Be(1L, "the generated tsvector stems 'Case' and matches 'cases'");
    }

    [Fact]
    public async Task A_vector_of_another_size_is_refused()
    {
        var store = db.Get<IMemoryStore>();
        var item = MemoryStoreContract.Lesson("l-size", $"size-{Guid.NewGuid():N}", null, "laptop-7");

        await FluentActions.Awaiting(() => store.RecordAsync(item, new float[3072], Ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*vector(1024)*3072*");
    }

    [Fact]
    public async Task Data_the_database_can_never_store_is_refused_for_good_and_nothing_is_written()
    {
        // An entity over the GIN entry limit (SQLSTATE 54000) and a NUL in text (22021) cannot be stored. MemoryRecords
        // keeps entities shorter; the store still classifies the error, so whatever else the data may hold fails once.
        var store = db.Get<IMemoryStore>();
        var scope = $"refused-{Guid.NewGuid():N}";
        // Random hex: PostgreSQL compresses index values, so a repeated character would fit; data an attacker shapes need not.
        var incompressible = string.Concat(Enumerable.Range(0, 100).Select(_ => Guid.NewGuid().ToString("N")));
        var tooLong = MemoryStoreContract.Case("c-long", scope, "true_positive", incompressible);
        var withNul = MemoryStoreContract.Case("c-nul", scope, "true_positive", "laptop-7");
        withNul = withNul with { Write = withNul.Write with { Reason = "Grounded.\0Hidden." } };

        foreach (var (item, sqlState) in new[] { (tooLong, "54000"), (withNul, "22021") })
        {
            var record = () => store.RecordAsync(item, HashingEmbeddingGenerator.Embed(item.Write.Text, 1024), Ct);
            var refused = (await record.Should().ThrowAsync<MemoryRefusedException>()).Which;
            refused.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(sqlState);
            refused.Message.Should().Contain(item.Write.Id).And.Contain(sqlState);
        }

        (await store.ListAsync(scope, cancellationToken: Ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("22021", true)]
    [InlineData("22P05", true)]
    [InlineData("54000", true)]
    [InlineData("08006", false)]
    [InlineData("42P01", false)]
    [InlineData("28P01", false)]
    [InlineData("40001", false)]
    [InlineData("53300", false)]
    public void Only_errors_caused_by_the_data_are_refusals(string sqlState, bool refused) =>
        PostgresMemoryStore.IsRefusedData(sqlState).Should().Be(refused);

    [Fact]
    public void Vectors_are_sent_in_pgvectors_text_form_with_round_trippable_floats() =>
        PostgresMemoryStore.VectorText([0.1f, -1f, 1e-7f]).Should().Be("[0.1,-1,1E-07]");
}
