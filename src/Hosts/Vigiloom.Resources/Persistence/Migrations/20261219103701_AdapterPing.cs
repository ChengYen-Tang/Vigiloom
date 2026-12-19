using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Resources.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261219103701_AdapterPing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AdapterPlanJson",
            schema: "resources",
            table: "Devices",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "NetworkAdaptersJson",
            schema: "resources",
            table: "Agents",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "NetworkGeneration",
            schema: "resources",
            table: "Agents",
            type: "bigint",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AdapterPlanJson",
            schema: "resources",
            table: "Devices");

        migrationBuilder.DropColumn(
            name: "NetworkAdaptersJson",
            schema: "resources",
            table: "Agents");

        migrationBuilder.DropColumn(
            name: "NetworkGeneration",
            schema: "resources",
            table: "Agents");
    }
}
