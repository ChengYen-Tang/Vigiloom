using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Network.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261219103713_AdapterPing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_PingRollups_DeviceId_WindowStart_Target_Location",
            schema: "network",
            table: "PingRollups");

        migrationBuilder.AddColumn<string>(
            name: "AdapterId",
            schema: "network",
            table: "PingTargets",
            type: "nvarchar(256)",
            maxLength: 256,
            nullable: true,
            collation: "Latin1_General_100_BIN2");

        migrationBuilder.AddColumn<string>(
            name: "AdapterId",
            schema: "network",
            table: "PingSamples",
            type: "nvarchar(256)",
            maxLength: 256,
            nullable: true,
            collation: "Latin1_General_100_BIN2");

        migrationBuilder.AddColumn<string>(
            name: "AdapterId",
            schema: "network",
            table: "PingRollups",
            type: "nvarchar(256)",
            maxLength: 256,
            nullable: true,
            collation: "Latin1_General_100_BIN2");

        migrationBuilder.CreateIndex(
            name: "IX_PingRollups_DeviceId_WindowStart_Target_Location",
            schema: "network",
            table: "PingRollups",
            columns: new[] { "DeviceId", "WindowStart", "Target", "Location", "AdapterId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_PingRollups_DeviceId_WindowStart_Target_Location",
            schema: "network",
            table: "PingRollups");

        migrationBuilder.DropColumn(
            name: "AdapterId",
            schema: "network",
            table: "PingTargets");

        migrationBuilder.DropColumn(
            name: "AdapterId",
            schema: "network",
            table: "PingSamples");

        migrationBuilder.DropColumn(
            name: "AdapterId",
            schema: "network",
            table: "PingRollups");

        migrationBuilder.CreateIndex(
            name: "IX_PingRollups_DeviceId_WindowStart_Target_Location",
            schema: "network",
            table: "PingRollups",
            columns: new[] { "DeviceId", "WindowStart", "Target", "Location" },
            unique: true);
    }
}
