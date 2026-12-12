using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261208154210_InventoryDeliveryBatching : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "InventoryDeliveryId",
            schema: "agent",
            table: "HostSecurityBatches",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "InventorySnapshotId",
            schema: "agent",
            table: "HostSecurityBatches",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "InventorySource",
            schema: "agent",
            table: "HostSecurityBatches",
            type: "int",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_HostSecurityBatches_AgentId_InventorySnapshotId_InventorySource_InventoryDeliveryId",
            schema: "agent",
            table: "HostSecurityBatches",
            columns: new[] { "AgentId", "InventorySnapshotId", "InventorySource", "InventoryDeliveryId" },
            filter: "[InventorySnapshotId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_HostSecurityBatches_InventoryDeliveryId",
            schema: "agent",
            table: "HostSecurityBatches",
            column: "InventoryDeliveryId",
            filter: "[InventoryDeliveryId] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (
                SELECT 1 FROM [agent].[HostSecurityBatches] WITH (TABLOCKX, HOLDLOCK)
                WHERE [InventoryDeliveryId] IS NOT NULL
            )
                THROW 51000, 'Finish pending inventory deliveries before rolling back inventory batching.', 1;
            """);

        migrationBuilder.DropIndex(
            name: "IX_HostSecurityBatches_AgentId_InventorySnapshotId_InventorySource_InventoryDeliveryId",
            schema: "agent",
            table: "HostSecurityBatches");

        migrationBuilder.DropIndex(
            name: "IX_HostSecurityBatches_InventoryDeliveryId",
            schema: "agent",
            table: "HostSecurityBatches");

        migrationBuilder.DropColumn(
            name: "InventoryDeliveryId",
            schema: "agent",
            table: "HostSecurityBatches");

        migrationBuilder.DropColumn(
            name: "InventorySnapshotId",
            schema: "agent",
            table: "HostSecurityBatches");

        migrationBuilder.DropColumn(
            name: "InventorySource",
            schema: "agent",
            table: "HostSecurityBatches");
    }
}
