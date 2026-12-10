using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Vigil.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261203222651_Stage2Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "agent_definitions",
            columns: table => new
            {
                name = table.Column<string>(type: "text", nullable: false),
                instructions_version = table.Column<string>(type: "text", nullable: false),
                spec = table.Column<string>(type: "jsonb", nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_agent_definitions", x => new { x.name, x.instructions_version });
            });

        migrationBuilder.CreateTable(
            name: "artifacts",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                investigation_id = table.Column<string>(type: "text", nullable: false),
                kind = table.Column<string>(type: "text", nullable: false),
                created_by = table.Column<string>(type: "text", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                content = table.Column<string>(type: "json", nullable: false),
                sha256 = table.Column<string>(type: "text", nullable: false),
                source = table.Column<string>(type: "text", nullable: false),
                summary = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_artifacts", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "context_packets",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                investigation_id = table.Column<string>(type: "text", nullable: false),
                agent = table.Column<string>(type: "text", nullable: false),
                workflow_id = table.Column<string>(type: "text", nullable: false),
                text = table.Column<string>(type: "text", nullable: false),
                sha256 = table.Column<string>(type: "text", nullable: false),
                estimated_tokens = table.Column<int>(type: "integer", nullable: false),
                sources = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_context_packets", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "investigation_events",
            columns: table => new
            {
                seq = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                event_id = table.Column<string>(type: "text", nullable: false),
                investigation_id = table.Column<string>(type: "text", nullable: false),
                type = table.Column<string>(type: "text", nullable: false),
                actor = table.Column<string>(type: "text", nullable: false),
                occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                payload = table.Column<string>(type: "jsonb", nullable: false),
                workflow_id = table.Column<string>(type: "text", nullable: true),
                trace_id = table.Column<string>(type: "text", nullable: true),
                recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_investigation_events", x => x.seq);
            });

        migrationBuilder.CreateTable(
            name: "investigations",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                scenario = table.Column<string>(type: "text", nullable: false),
                alert = table.Column<string>(type: "text", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_investigations", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_artifacts_investigation_id_kind",
            table: "artifacts",
            columns: new[] { "investigation_id", "kind" });

        migrationBuilder.CreateIndex(
            name: "IX_context_packets_investigation_id",
            table: "context_packets",
            column: "investigation_id");

        migrationBuilder.CreateIndex(
            name: "IX_investigation_events_event_id",
            table: "investigation_events",
            column: "event_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_investigation_events_investigation_id_seq",
            table: "investigation_events",
            columns: new[] { "investigation_id", "seq" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "agent_definitions");

        migrationBuilder.DropTable(
            name: "artifacts");

        migrationBuilder.DropTable(
            name: "context_packets");

        migrationBuilder.DropTable(
            name: "investigation_events");

        migrationBuilder.DropTable(
            name: "investigations");
    }
}
