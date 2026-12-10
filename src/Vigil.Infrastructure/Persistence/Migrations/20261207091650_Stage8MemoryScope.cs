using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigil.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261207091650_Stage8MemoryScope : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "memory_scope",
            table: "investigations",
            type: "text",
            nullable: false,
            defaultValue: "default");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "memory_scope",
            table: "investigations");
    }
}
