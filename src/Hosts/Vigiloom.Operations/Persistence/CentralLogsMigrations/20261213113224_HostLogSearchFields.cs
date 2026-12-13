using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.CentralLogsMigrations;

/// <inheritdoc />
public partial class _20261213113224_HostLogSearchFields : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Channel",
            schema: "logs",
            table: "HostLogs",
            type: "nvarchar(512)",
            maxLength: 512,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EventProcess",
            schema: "logs",
            table: "HostLogs",
            type: "nvarchar(512)",
            maxLength: 512,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EventUser",
            schema: "logs",
            table: "HostLogs",
            type: "nvarchar(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Summary",
            schema: "logs",
            table: "HostLogs",
            type: "nvarchar(240)",
            maxLength: 240,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Channel",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.DropColumn(
            name: "EventProcess",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.DropColumn(
            name: "EventUser",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.DropColumn(
            name: "Summary",
            schema: "logs",
            table: "HostLogs");
    }
}
