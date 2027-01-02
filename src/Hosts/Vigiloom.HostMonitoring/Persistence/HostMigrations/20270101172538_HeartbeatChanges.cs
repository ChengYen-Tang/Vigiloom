using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20270101172538_HeartbeatChanges : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "FirstHeartbeatAt",
            schema: "agent",
            table: "HostAgentStatuses",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastInterruptedAt",
            schema: "agent",
            table: "HostAgentStatuses",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastRecoveredAt",
            schema: "agent",
            table: "HostAgentStatuses",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "PreviousRecoveredAt",
            schema: "agent",
            table: "HostAgentStatuses",
            type: "datetimeoffset",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "FirstHeartbeatAt",
            schema: "agent",
            table: "HostAgentStatuses");

        migrationBuilder.DropColumn(
            name: "LastInterruptedAt",
            schema: "agent",
            table: "HostAgentStatuses");

        migrationBuilder.DropColumn(
            name: "LastRecoveredAt",
            schema: "agent",
            table: "HostAgentStatuses");

        migrationBuilder.DropColumn(
            name: "PreviousRecoveredAt",
            schema: "agent",
            table: "HostAgentStatuses");
    }
}
