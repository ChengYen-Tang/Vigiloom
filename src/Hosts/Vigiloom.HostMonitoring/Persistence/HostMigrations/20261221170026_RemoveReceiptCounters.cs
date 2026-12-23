using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261221170026_RemoveReceiptCounters : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "InboxReceiptCount",
            schema: "agent",
            table: "HostInboxStates");

        migrationBuilder.DropColumn(
            name: "InboxReceiptPayloadBytes",
            schema: "agent",
            table: "HostInboxStates");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "InboxReceiptCount",
            schema: "agent",
            table: "HostInboxStates",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "InboxReceiptPayloadBytes",
            schema: "agent",
            table: "HostInboxStates",
            type: "bigint",
            nullable: true);
    }
}
