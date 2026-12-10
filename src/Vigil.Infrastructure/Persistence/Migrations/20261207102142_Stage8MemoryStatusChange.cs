using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigil.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261207102142_Stage8MemoryStatusChange : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "status_change_reason",
            table: "memory_items",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "status_changed_at",
            table: "memory_items",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "status_changed_by",
            table: "memory_items",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "status_change_reason",
            table: "memory_items");

        migrationBuilder.DropColumn(
            name: "status_changed_at",
            table: "memory_items");

        migrationBuilder.DropColumn(
            name: "status_changed_by",
            table: "memory_items");
    }
}
