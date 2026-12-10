using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL implementations of the persistence ports. Writes are idempotent (<c>ON CONFLICT DO NOTHING</c> on the
/// natural id). Event appends hold a transaction-scoped advisory lock, so sequence numbers commit in increasing order and
/// a reader resuming after seq n can never miss an event (no "late-committing lower seq" gap). Each append notifies
/// <see cref="EventChannel"/> with the investigation id.
/// </summary>
public sealed class PostgresStores(NpgsqlDataSource dataSource)
    : IInvestigationStore, IEventLog, IArtifactStore, IContextPacketStore, IAgentDefinitionStore
{
    /// <summary>Advisory lock key that serializes event appends.</summary>
    private const long EventAppendLock = 0x5649_4749_4C45_5631; // "VIGILEV1"

    /// <summary>The <c>LISTEN/NOTIFY</c> channel; the payload is the investigation id.</summary>
    public const string EventChannel = "vigil_events";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<bool> RegisterAsync(InvestigationRecord investigation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(investigation);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO investigations (id, scenario, alert, started_at, memory_scope) VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (id) DO NOTHING
            """);
        command.Parameters.Add(new() { Value = investigation.Id });
        command.Parameters.Add(new() { Value = investigation.Scenario });
        command.Parameters.Add(new() { Value = investigation.Alert });
        command.Parameters.Add(new() { Value = investigation.StartedAt });
        command.Parameters.Add(new() { Value = investigation.MemoryScope });
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
        {
            return true;
        }

        return await GetAsync(investigation.Id, cancellationToken) is { } existing && existing.IsSameRegistration(investigation);
    }

    public async Task<InvestigationRecord?> GetAsync(string investigationId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("SELECT id, scenario, alert, started_at, memory_scope FROM investigations WHERE id = $1");
        command.Parameters.Add(new() { Value = investigationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new InvestigationRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3), reader.GetString(4))
            : null;
    }

    public async Task AppendAsync(IReadOnlyList<InvestigationEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection, transaction);

        var lockCommand = new NpgsqlBatchCommand("SELECT pg_advisory_xact_lock($1)");
        lockCommand.Parameters.Add(new() { Value = EventAppendLock });
        batch.BatchCommands.Add(lockCommand);

        foreach (var e in events)
        {
            var insert = new NpgsqlBatchCommand("""
                INSERT INTO investigation_events (event_id, investigation_id, type, actor, occurred_at, payload, workflow_id, trace_id)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                ON CONFLICT (event_id) DO NOTHING
                """);
            insert.Parameters.Add(new() { Value = e.EventId });
            insert.Parameters.Add(new() { Value = e.InvestigationId });
            insert.Parameters.Add(new() { Value = e.Type });
            insert.Parameters.Add(new() { Value = e.Actor });
            insert.Parameters.Add(new() { Value = e.OccurredAt });
            insert.Parameters.Add(new() { Value = e.Payload, NpgsqlDbType = NpgsqlDbType.Jsonb });
            insert.Parameters.Add(new() { Value = (object?)e.WorkflowId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new() { Value = (object?)e.TraceId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            batch.BatchCommands.Add(insert);
        }

        // Wake the API's listeners; PostgreSQL delivers notifications only on commit, after the events are visible.
        foreach (var investigationId in events.Select(e => e.InvestigationId).Distinct(StringComparer.Ordinal))
        {
            var notify = new NpgsqlBatchCommand("SELECT pg_notify($1, $2)");
            notify.Parameters.Add(new() { Value = EventChannel });
            notify.Parameters.Add(new() { Value = investigationId });
            batch.BatchCommands.Add(notify);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<IReadOnlyList<StoredEvent>> ReadAsync(
        string investigationId, long afterSeq = 0, int limit = int.MaxValue, CancellationToken cancellationToken = default) =>
        ReadEventsAsync("investigation_id = $1 AND seq > $2", investigationId, afterSeq, limit, cancellationToken);

    public Task<IReadOnlyList<StoredEvent>> ReadAllAsync(long afterSeq, int limit, CancellationToken cancellationToken = default) =>
        ReadEventsAsync("$1::text IS NULL AND seq > $2", null, afterSeq, limit, cancellationToken);

    private async Task<IReadOnlyList<StoredEvent>> ReadEventsAsync(
        string filter, string? investigationId, long afterSeq, int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            SELECT seq, event_id, investigation_id, type, actor, occurred_at, payload::text, workflow_id, trace_id, recorded_at
            FROM investigation_events WHERE {filter} ORDER BY seq LIMIT $3
            """);
        command.Parameters.Add(new() { Value = (object?)investigationId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new() { Value = afterSeq });
        command.Parameters.Add(new() { Value = (long)limit });

        var result = new List<StoredEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new StoredEvent(reader.GetInt64(0), new InvestigationEvent(
                reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)),
                reader.GetFieldValue<DateTimeOffset>(9)));
        }

        return result;
    }

    public async Task PutAsync(Artifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO artifacts (id, investigation_id, kind, created_by, created_at, content, sha256, source, summary)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (id) DO NOTHING
            """);
        command.Parameters.Add(new() { Value = artifact.Id });
        command.Parameters.Add(new() { Value = artifact.InvestigationId });
        command.Parameters.Add(new() { Value = artifact.Kind });
        command.Parameters.Add(new() { Value = artifact.CreatedBy });
        command.Parameters.Add(new() { Value = artifact.CreatedAt });
        command.Parameters.Add(new() { Value = artifact.Content, NpgsqlDbType = NpgsqlDbType.Json });
        command.Parameters.Add(new() { Value = artifact.Sha256 });
        command.Parameters.Add(new() { Value = artifact.Source });
        command.Parameters.Add(new() { Value = artifact.Summary });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Artifact>> ListAsync(
        string investigationId, IReadOnlyCollection<string>? kinds = null, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id, investigation_id, kind, created_by, created_at, content::text, sha256, source, summary
            FROM artifacts WHERE investigation_id = $1 AND ($2::text[] IS NULL OR kind = ANY($2)) ORDER BY created_at, id
            """);
        command.Parameters.Add(new() { Value = investigationId });
        command.Parameters.Add(new() { Value = kinds is null ? DBNull.Value : kinds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });

        var result = new List<Artifact>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new Artifact(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetFieldValue<DateTimeOffset>(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8)));
        }

        return result;
    }

    public async Task SaveAsync(ContextPacket packet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO context_packets (id, investigation_id, agent, workflow_id, text, sha256, estimated_tokens, sources, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (id) DO NOTHING
            """);
        command.Parameters.Add(new() { Value = packet.Id });
        command.Parameters.Add(new() { Value = packet.InvestigationId });
        command.Parameters.Add(new() { Value = packet.Agent });
        command.Parameters.Add(new() { Value = packet.WorkflowId });
        command.Parameters.Add(new() { Value = packet.Text });
        command.Parameters.Add(new() { Value = packet.Sha256 });
        command.Parameters.Add(new() { Value = packet.EstimatedTokens });
        command.Parameters.Add(new() { Value = JsonSerializer.Serialize(packet.Sources, Json), NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(new() { Value = packet.CreatedAt });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    async Task<IReadOnlyList<ContextPacket>> IContextPacketStore.ListAsync(string investigationId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id, investigation_id, agent, workflow_id, text, sha256, estimated_tokens, sources::text, created_at
            FROM context_packets WHERE investigation_id = $1 ORDER BY created_at, id
            """);
        command.Parameters.Add(new() { Value = investigationId });

        var result = new List<ContextPacket>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ContextPacket(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetInt32(6),
                JsonSerializer.Deserialize<List<ArtifactRef>>(reader.GetString(7), Json) ?? [],
                reader.GetFieldValue<DateTimeOffset>(8)));
        }

        return result;
    }

    public async Task PublishAsync(IReadOnlyList<AgentSpec> specs, DateTimeOffset publishedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specs);
        foreach (var spec in specs)
        {
            await using var command = dataSource.CreateCommand("""
                INSERT INTO agent_definitions (name, instructions_version, spec, published_at) VALUES ($1, $2, $3, $4)
                ON CONFLICT (name, instructions_version) DO NOTHING
                """);
            command.Parameters.Add(new() { Value = spec.Name });
            command.Parameters.Add(new() { Value = spec.InstructionsVersion });
            command.Parameters.Add(new() { Value = JsonSerializer.Serialize(spec, Json), NpgsqlDbType = NpgsqlDbType.Jsonb });
            command.Parameters.Add(new() { Value = publishedAt });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    async Task<IReadOnlyList<AgentSpec>> IAgentDefinitionStore.ListAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT spec::text FROM agent_definitions ORDER BY name, published_at DESC");
        var result = new List<AgentSpec>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(JsonSerializer.Deserialize<AgentSpec>(reader.GetString(0), Json)!);
        }

        return result;
    }
}
