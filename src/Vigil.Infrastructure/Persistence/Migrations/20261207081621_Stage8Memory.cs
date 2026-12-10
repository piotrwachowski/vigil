using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;
using Pgvector;

#nullable disable

namespace Vigil.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261207081621_Stage8Memory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:vector", ",,");

        migrationBuilder.CreateTable(
            name: "memory_items",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                scope = table.Column<string>(type: "text", nullable: false),
                kind = table.Column<string>(type: "text", nullable: false),
                investigation_id = table.Column<string>(type: "text", nullable: false),
                decision_id = table.Column<string>(type: "text", nullable: false),
                actor = table.Column<string>(type: "text", nullable: false),
                alert = table.Column<string>(type: "text", nullable: false),
                entities = table.Column<string[]>(type: "text[]", nullable: false),
                classification = table.Column<string>(type: "text", nullable: true),
                disposition = table.Column<string>(type: "text", nullable: true),
                text = table.Column<string>(type: "text", nullable: false),
                reason = table.Column<string>(type: "text", nullable: false),
                decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                status = table.Column<string>(type: "text", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                review_by = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                embedding_model = table.Column<string>(type: "text", nullable: false),
                embedding_dimensions = table.Column<int>(type: "integer", nullable: false),
                embedding = table.Column<Vector>(type: "vector(1024)", nullable: false),
                conflicts_with = table.Column<string[]>(type: "text[]", nullable: false),
                search = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: false)
                    .Annotation("Npgsql:TsVectorConfig", "english")
                    .Annotation("Npgsql:TsVectorProperties", new[] { "text" })
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_memory_items", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_memory_items_embedding",
            table: "memory_items",
            column: "embedding")
            .Annotation("Npgsql:IndexMethod", "hnsw")
            .Annotation("Npgsql:IndexOperators", new[] { "vector_cosine_ops" });

        migrationBuilder.CreateIndex(
            name: "IX_memory_items_entities",
            table: "memory_items",
            column: "entities")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_memory_items_scope_kind_status",
            table: "memory_items",
            columns: new[] { "scope", "kind", "status" });

        migrationBuilder.CreateIndex(
            name: "IX_memory_items_search",
            table: "memory_items",
            column: "search")
            .Annotation("Npgsql:IndexMethod", "gin");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "memory_items");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
    }
}
