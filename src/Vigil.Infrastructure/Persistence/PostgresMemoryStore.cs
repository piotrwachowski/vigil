using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Vigil.Contracts.Memory;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// Persistent memory in PostgreSQL with pgvector. Raw SQL, like the other stores: the insert is idempotent by
/// id, and a new lesson's conflict check runs in the same transaction under a per-scope advisory lock, so two lessons
/// written at once cannot both miss each other. Vectors are passed as text and cast (<c>$n::vector</c>), so the data
/// source needs no pgvector type plugin.
/// </summary>
public sealed class PostgresMemoryStore(NpgsqlDataSource dataSource) : IMemoryStore
{
    private const string Columns = """
        id, scope, kind, investigation_id, decision_id, actor, alert, entities, classification, disposition, text, reason,
        decided_at, status, expires_at, review_by, embedding_model, embedding_dimensions, conflicts_with,
        status_changed_by, status_change_reason, status_changed_at
        """;

    // What a write sets (a new item has no status change yet).
    private static readonly string InsertColumns = Columns[..Columns.IndexOf("status_changed_by", StringComparison.Ordinal)].TrimEnd().TrimEnd(',');

    // The columns qualified with the table alias "m" (the search joins memory_items).
    private static readonly string Prefixed = string.Join(", ", Columns.Split(',').Select(column => $"m.{column.Trim()}"));

    public async Task<MemoryReceipt> RecordAsync(MemoryItem item, ReadOnlyMemory<float> embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (embedding.Length != MemoryItemEntity.Dimensions)
        {
            throw new ArgumentException($"The memory table holds vector({MemoryItemEntity.Dimensions}); got {embedding.Length} dimensions.", nameof(embedding));
        }

        try
        {
            return await InsertAsync(item, embedding, cancellationToken);
        }
        catch (PostgresException refused) when (IsRefusedData(refused.SqlState))
        {
            throw new MemoryRefusedException($"The database refused memory item '{item.Write.Id}': {refused.SqlState} {refused.MessageText}", refused);
        }
    }

    /// <summary>
    /// PostgreSQL error classes caused by the data itself, which a retry of the same item cannot fix:
    /// 22 data exception (e.g. 22021, a NUL character in text) and 54 program limit exceeded (e.g. 54000, an index entry over
    /// the GIN limit). Npgsql's <c>IsTransient</c> counts neither as transient. Other errors (connections, a missing table
    /// before the migration ran, a wrong password) stay retryable.
    /// </summary>
    public static bool IsRefusedData(string sqlState) =>
        sqlState.StartsWith("22", StringComparison.Ordinal) || sqlState.StartsWith("54", StringComparison.Ordinal);

    private async Task<MemoryReceipt> InsertAsync(MemoryItem item, ReadOnlyMemory<float> embedding, CancellationToken cancellationToken)
    {
        var w = item.Write;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('vigil-memory:' || $1, 0))", connection, transaction))
        {
            lockCommand.Parameters.Add(new() { Value = w.Scope });
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = new NpgsqlCommand($"""
            INSERT INTO memory_items ({InsertColumns}, embedding)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20::vector)
            ON CONFLICT (id) DO NOTHING
            """, connection, transaction);
        insert.Parameters.Add(new() { Value = w.Id });
        insert.Parameters.Add(new() { Value = w.Scope });
        insert.Parameters.Add(new() { Value = w.Kind });
        insert.Parameters.Add(new() { Value = w.InvestigationId });
        insert.Parameters.Add(new() { Value = w.DecisionId });
        insert.Parameters.Add(new() { Value = w.Actor });
        insert.Parameters.Add(new() { Value = w.Alert });
        insert.Parameters.Add(new() { Value = w.Entities.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        insert.Parameters.Add(new() { Value = (object?)w.Classification ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        insert.Parameters.Add(new() { Value = (object?)w.Disposition ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        insert.Parameters.Add(new() { Value = w.Text });
        insert.Parameters.Add(new() { Value = w.Reason });
        insert.Parameters.Add(new() { Value = w.DecidedAt });
        insert.Parameters.Add(new() { Value = item.Status });
        insert.Parameters.Add(new() { Value = (object?)item.ExpiresAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        insert.Parameters.Add(new() { Value = (object?)item.ReviewBy ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        insert.Parameters.Add(new() { Value = item.EmbeddingModel });
        insert.Parameters.Add(new() { Value = item.Dimensions });
        insert.Parameters.Add(new() { Value = item.ConflictsWith.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        insert.Parameters.Add(new() { Value = VectorText(embedding.Span) });
        var created = await insert.ExecuteNonQueryAsync(cancellationToken) == 1;

        if (created && w.Kind == MemoryKinds.Lesson && w.Classification is not null)
        {
            // The rule of MemoryConflicts.Contradicts, in SQL.
            await using var mark = new NpgsqlCommand("""
                UPDATE memory_items SET status = 'conflict', conflicts_with = array_append(conflicts_with, $1)
                WHERE scope = $2 AND kind = 'lesson' AND status = 'in_use' AND id <> $1
                  AND classification IS NOT NULL AND classification <> $3 AND entities && $4
                RETURNING id
                """, connection, transaction);
            mark.Parameters.Add(new() { Value = w.Id });
            mark.Parameters.Add(new() { Value = w.Scope });
            mark.Parameters.Add(new() { Value = w.Classification });
            mark.Parameters.Add(new() { Value = w.Entities.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            List<string> conflicts = [];
            await using (var reader = await mark.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    conflicts.Add(reader.GetString(0));
                }
            }

            if (conflicts.Count > 0)
            {
                await using var self = new NpgsqlCommand(
                    "UPDATE memory_items SET status = 'conflict', conflicts_with = $2 WHERE id = $1", connection, transaction);
                self.Parameters.Add(new() { Value = w.Id });
                self.Parameters.Add(new() { Value = conflicts.Order(StringComparer.Ordinal).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
                await self.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using var read = new NpgsqlCommand("SELECT kind, status, conflicts_with FROM memory_items WHERE id = $1", connection, transaction);
        read.Parameters.Add(new() { Value = w.Id });
        MemoryReceipt receipt;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            receipt = new MemoryReceipt(w.Id, reader.GetString(0), reader.GetString(1), reader.GetFieldValue<string[]>(2), created);
        }

        await transaction.CommitAsync(cancellationToken);
        return receipt;
    }

    /// <summary>Candidates per ranked list before fusion.</summary>
    public const int CandidatesPerList = 20;

    /// <summary>The reciprocal rank fusion constant.</summary>
    public const int RrfK = 60;

    public async Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryQuery query, ReadOnlyMemory<float> embedding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        const string Filter = "scope = $1 AND kind = ANY($2) AND status = 'in_use' AND (expires_at IS NULL OR expires_at > $3)";
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Approximate indexes filter after the scan; iterative scans keep scanning until enough rows match.
        await using (var iterative = new NpgsqlCommand("SET LOCAL hnsw.iterative_scan = strict_order", connection, transaction))
        {
            await iterative.ExecuteNonQueryAsync(cancellationToken);
        }

        // Three ranked lists (entities, full text, vector) fused by reciprocal rank.
        // Full text ORs the query's words: an alert used as a query would almost never match all of them.
        await using var search = new NpgsqlCommand($"""
            WITH semantic AS (
                SELECT id, RANK() OVER (ORDER BY embedding <=> $4::vector) AS r
                FROM memory_items WHERE {Filter}
                ORDER BY embedding <=> $4::vector LIMIT $9
            ),
            keyword AS (
                SELECT id, RANK() OVER (ORDER BY ts_rank_cd(search, q) DESC) AS r
                FROM memory_items, to_tsquery('english', replace(plainto_tsquery('english', $5)::text, ' & ', ' | ')) q
                WHERE {Filter} AND search @@ q
                ORDER BY ts_rank_cd(search, q) DESC LIMIT $9
            ),
            entity AS (
                SELECT id, RANK() OVER (ORDER BY cardinality(ARRAY(SELECT unnest(entities) INTERSECT SELECT unnest($6::text[]))) DESC) AS r
                FROM memory_items WHERE {Filter} AND entities && $6
                ORDER BY cardinality(ARRAY(SELECT unnest(entities) INTERSECT SELECT unnest($6::text[]))) DESC, decided_at DESC LIMIT $9
            ),
            fused AS (
                SELECT id, sum(1.0 / ($10 + r)) AS score
                FROM (SELECT id, r FROM semantic UNION ALL SELECT id, r FROM keyword UNION ALL SELECT id, r FROM entity) ranked
                GROUP BY id
            )
            SELECT {Prefixed}, f.score::float8,
                   ARRAY(SELECT unnest(m.entities) INTERSECT SELECT unnest($6::text[]))
            FROM fused f JOIN memory_items m ON m.id = f.id
            WHERE NOT $7 OR m.entities && $6
            ORDER BY f.score DESC, m.decided_at DESC, m.id
            LIMIT $8
            """, connection, transaction);
        search.Parameters.Add(new() { Value = query.Scope });
        search.Parameters.Add(new() { Value = query.Kinds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        search.Parameters.Add(new() { Value = query.AsOf });
        search.Parameters.Add(new() { Value = VectorText(embedding.Span) });
        search.Parameters.Add(new() { Value = query.Text });
        search.Parameters.Add(new() { Value = query.Entities.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        search.Parameters.Add(new() { Value = query.SharedEntityOnly });
        search.Parameters.Add(new() { Value = query.Limit });
        search.Parameters.Add(new() { Value = CandidatesPerList });
        search.Parameters.Add(new() { Value = RrfK });

        var hits = new List<MemoryHit>();
        await using (var reader = await search.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                hits.Add(new MemoryHit(Read(reader), reader.GetDouble(22), reader.GetFieldValue<string[]>(23)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return hits;
    }

    public async Task<MemoryStatusReceipt> ChangeStatusAsync(MemoryStatusChange change, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Status is not (MemoryStatuses.InUse or MemoryStatuses.NotInUse))
        {
            throw new MemoryChangeRefusedException($"A person sets '{MemoryStatuses.InUse}' or '{MemoryStatuses.NotInUse}', not '{change.Status}'.");
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('vigil-memory:' || $1, 0))", connection, transaction))
        {
            lockCommand.Parameters.Add(new() { Value = change.Scope });
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        string kind, investigationId, previous;
        string? classification;
        string[] entities;
        await using (var read = new NpgsqlCommand(
            "SELECT kind, status, classification, entities, investigation_id FROM memory_items WHERE id = $1 AND scope = $2 FOR UPDATE", connection, transaction))
        {
            read.Parameters.Add(new() { Value = change.ItemId });
            read.Parameters.Add(new() { Value = change.Scope });
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new MemoryChangeRefusedException($"No memory item '{change.ItemId}' in scope '{change.Scope}'.", unknownItem: true);
            }

            (kind, previous, classification, entities, investigationId) = (reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetFieldValue<string[]>(3), reader.GetString(4));
        }

        if (change.Status == MemoryStatuses.InUse && kind == MemoryKinds.Lesson && classification is not null)
        {
            // The rule of MemoryConflicts.Contradicts: a lesson goes back in use only once nothing in use contradicts it.
            await using var conflicts = new NpgsqlCommand("""
                SELECT id FROM memory_items
                WHERE scope = $1 AND kind = 'lesson' AND status = 'in_use' AND id <> $2
                  AND classification IS NOT NULL AND classification <> $3 AND entities && $4
                ORDER BY id
                """, connection, transaction);
            conflicts.Parameters.Add(new() { Value = change.Scope });
            conflicts.Parameters.Add(new() { Value = change.ItemId });
            conflicts.Parameters.Add(new() { Value = classification });
            conflicts.Parameters.Add(new() { Value = entities, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            List<string> found = [];
            await using (var reader = await conflicts.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    found.Add(reader.GetString(0));
                }
            }

            if (found.Count > 0)
            {
                throw new MemoryChangeRefusedException(MemoryConflicts.StillContradicts(change.ItemId, found));
            }
        }

        await using (var update = new NpgsqlCommand("""
            UPDATE memory_items SET status = $2, status_changed_by = $3, status_change_reason = $4, status_changed_at = $5
            WHERE id = $1
            """, connection, transaction))
        {
            update.Parameters.Add(new() { Value = change.ItemId });
            update.Parameters.Add(new() { Value = change.Status });
            update.Parameters.Add(new() { Value = change.Actor });
            update.Parameters.Add(new() { Value = change.Reason });
            update.Parameters.Add(new() { Value = at });
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new MemoryStatusReceipt(change.ItemId, kind, investigationId, previous, change.Status);
    }

    public async Task<IReadOnlyList<MemoryItem>> ListAsync(string scope, string? kind = null, int limit = 500, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand($"""
            SELECT {Columns} FROM memory_items
            WHERE scope = $1 AND ($2::text IS NULL OR kind = $2) ORDER BY decided_at DESC, id LIMIT $3
            """);
        command.Parameters.Add(new() { Value = scope });
        command.Parameters.Add(new() { Value = (object?)kind ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new() { Value = Math.Max(limit, 0) });

        var result = new List<MemoryItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    private static MemoryItem Read(NpgsqlDataReader reader) => new(
        new MemoryWrite(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), reader.GetFieldValue<string[]>(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetString(10), reader.GetString(11), reader.GetFieldValue<DateTimeOffset>(12)),
        reader.GetString(13),
        reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
        reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
        reader.GetString(16),
        reader.GetInt32(17),
        reader.GetFieldValue<string[]>(18),
        reader.IsDBNull(19) ? null : new MemoryStatusNote(
            reader.GetString(13), reader.GetString(19), reader.GetString(20), reader.GetFieldValue<DateTimeOffset>(21)));

    /// <summary>pgvector's text form: <c>[0.1,0.2,...]</c>, round-trippable floats.</summary>
    public static string VectorText(ReadOnlySpan<float> vector)
    {
        var text = new StringBuilder(vector.Length * 12).Append('[');
        for (var i = 0; i < vector.Length; i++)
        {
            text.Append(i == 0 ? string.Empty : ",").Append(vector[i].ToString("R", CultureInfo.InvariantCulture));
        }

        return text.Append(']').ToString();
    }
}
