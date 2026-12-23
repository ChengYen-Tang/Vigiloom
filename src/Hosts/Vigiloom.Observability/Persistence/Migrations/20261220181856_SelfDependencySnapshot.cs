using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220181856_SelfDependencySnapshot : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DependenciesJson",
            schema: "service",
            table: "HealthSchedules",
            type: "nvarchar(2048)",
            maxLength: 2048,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "DependenciesJson",
            schema: "service",
            table: "HealthSchedules");
    }
}
