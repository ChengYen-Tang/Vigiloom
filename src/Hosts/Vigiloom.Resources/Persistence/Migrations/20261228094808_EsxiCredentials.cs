using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Resources.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261228094808_EsxiCredentials : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<byte[]>(
            name: "EsxiCredentials",
            schema: "resources",
            table: "Devices",
            type: "varbinary(max)",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Devices_Esxi",
            schema: "resources",
            table: "Devices",
            column: "Id",
            filter: "[EsxiCredentials] IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Devices_Monitor",
            schema: "resources",
            table: "Devices",
            sql: "[HasAgent] = 0 OR [EsxiCredentials] IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Devices_Esxi",
            schema: "resources",
            table: "Devices");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Devices_Monitor",
            schema: "resources",
            table: "Devices");

        migrationBuilder.DropColumn(
            name: "EsxiCredentials",
            schema: "resources",
            table: "Devices");
    }
}
