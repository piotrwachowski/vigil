using System.Text;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;
using Pgvector;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// Vigil's PostgreSQL schema (EF Core 11 model and migrations). Writes on the hot path go through the Npgsql stores
/// (explicit idempotency and ordering); EF defines the schema and serves read models.
/// </summary>
public sealed class VigilDbContext(DbContextOptions<VigilDbContext> options) : DbContext(options)
{
    public DbSet<InvestigationEntity> Investigations => Set<InvestigationEntity>();

    public DbSet<InvestigationEventEntity> InvestigationEvents => Set<InvestigationEventEntity>();

    public DbSet<ArtifactEntity> Artifacts => Set<ArtifactEntity>();

    public DbSet<ContextPacketEntity> ContextPackets => Set<ContextPacketEntity>();

    public DbSet<AgentDefinitionEntity> AgentDefinitions => Set<AgentDefinitionEntity>();

    public DbSet<MemoryItemEntity> MemoryItems => Set<MemoryItemEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<InvestigationEntity>(entity =>
        {
            entity.ToTable("investigations");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MemoryScope).HasDefaultValue("default");
        });

        modelBuilder.Entity<InvestigationEventEntity>(entity =>
        {
            entity.ToTable("investigation_events");
            entity.HasKey(e => e.Seq);
            entity.Property(e => e.Seq).UseIdentityAlwaysColumn();
            entity.HasIndex(e => e.EventId).IsUnique();
            entity.HasIndex(e => new { e.InvestigationId, e.Seq });
            entity.Property(e => e.Payload).HasColumnType("jsonb");
            // clock_timestamp(), not now(): the time of the insert, not of the transaction start (latency is measured from it).
            entity.Property(e => e.RecordedAt).HasDefaultValueSql("clock_timestamp()");
        });

        modelBuilder.Entity<ArtifactEntity>(entity =>
        {
            entity.ToTable("artifacts");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.InvestigationId, e.Kind });
            // json (not jsonb): stored verbatim, so the SHA-256 of the content stays verifiable.
            entity.Property(e => e.Content).HasColumnType("json");
        });

        modelBuilder.Entity<ContextPacketEntity>(entity =>
        {
            entity.ToTable("context_packets");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.InvestigationId);
            entity.Property(e => e.Sources).HasColumnType("jsonb");
        });

        modelBuilder.Entity<AgentDefinitionEntity>(entity =>
        {
            entity.ToTable("agent_definitions");
            entity.HasKey(e => new { e.Name, e.InstructionsVersion });
            entity.Property(e => e.Spec).HasColumnType("jsonb");
        });

        // Persistent memory. Written and searched by PostgresMemoryStore in raw SQL; EF owns the schema.
        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.Entity<MemoryItemEntity>(entity =>
        {
            entity.ToTable("memory_items");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Scope, e.Kind, e.Status });
            // PrimitiveCollection, not Property: EF Core 11 maps an array configured with Property() as a scalar.
            entity.PrimitiveCollection(e => e.Entities);
            entity.HasIndex(e => e.Entities).HasMethod("gin");
            entity.PrimitiveCollection(e => e.ConflictsWith);
            entity.Property(e => e.Embedding).HasColumnType($"vector({MemoryItemEntity.Dimensions})");
            // HNSW with pgvector's defaults (m 16, ef_construction 64); cosine distance, as the embeddings are normalized.
            entity.HasIndex(e => e.Embedding).HasMethod("hnsw").HasOperators("vector_cosine_ops");
            // Full text over the prose; identifiers match through Entities (the parser splits names such as LAPTOP-51).
            entity.HasGeneratedTsVectorColumn(e => e.Search, "english", e => new { e.Text })
                .HasIndex(e => e.Search).HasMethod("gin");
        });

        // snake_case columns, matching the raw SQL of the stores.
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(type => type.GetProperties()))
        {
            property.SetColumnName(SnakeCase(property.Name));
        }
    }

    internal static string SnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }
}

public sealed class InvestigationEntity
{
    public required string Id { get; set; }

    public required string Scenario { get; set; }

    public required string Alert { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    /// <summary>The memory scope; <c>default</c> unless the investigation was started with another.</summary>
    public string MemoryScope { get; set; } = "default";
}

public sealed class InvestigationEventEntity
{
    public long Seq { get; set; }

    public required string EventId { get; set; }

    public required string InvestigationId { get; set; }

    public required string Type { get; set; }

    public required string Actor { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public required string Payload { get; set; }

    public string? WorkflowId { get; set; }

    public string? TraceId { get; set; }

    public DateTimeOffset RecordedAt { get; set; }
}

public sealed class ArtifactEntity
{
    public required string Id { get; set; }

    public required string InvestigationId { get; set; }

    public required string Kind { get; set; }

    public required string CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public required string Content { get; set; }

    public required string Sha256 { get; set; }

    public required string Source { get; set; }

    public required string Summary { get; set; }
}

public sealed class ContextPacketEntity
{
    public required string Id { get; set; }

    public required string InvestigationId { get; set; }

    public required string Agent { get; set; }

    public required string WorkflowId { get; set; }

    public required string Text { get; set; }

    public required string Sha256 { get; set; }

    public int EstimatedTokens { get; set; }

    public required string Sources { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AgentDefinitionEntity
{
    public required string Name { get; set; }

    public required string InstructionsVersion { get; set; }

    /// <summary>The full <c>AgentSpec</c> as JSON.</summary>
    public required string Spec { get; set; }

    public DateTimeOffset PublishedAt { get; set; }
}

public sealed class MemoryItemEntity
{
    /// <summary>The column's dimensions (<c>vector(1024)</c>); a different model size needs a migration and re-embedding.</summary>
    public const int Dimensions = 1024;

    public required string Id { get; set; }

    public required string Scope { get; set; }

    public required string Kind { get; set; }

    public required string InvestigationId { get; set; }

    public required string DecisionId { get; set; }

    public required string Actor { get; set; }

    public required string Alert { get; set; }

    public required string[] Entities { get; set; }

    public string? Classification { get; set; }

    public string? Disposition { get; set; }

    public required string Text { get; set; }

    public required string Reason { get; set; }

    public DateTimeOffset DecidedAt { get; set; }

    public required string Status { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? ReviewBy { get; set; }

    public required string EmbeddingModel { get; set; }

    public int EmbeddingDimensions { get; set; }

    public required Vector Embedding { get; set; }

    public required string[] ConflictsWith { get; set; }

    /// <summary>The last status change by a person (audit): who, why, when.</summary>
    public string? StatusChangedBy { get; set; }

    public string? StatusChangeReason { get; set; }

    public DateTimeOffset? StatusChangedAt { get; set; }

    public NpgsqlTsVector Search { get; set; } = null!;
}
