using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261228095112_EsxiState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "EsxiStates",
            schema: "agent",
            columns: table => new
            {
                DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Lease = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                DueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                CheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                ObservedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                MachinesAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                Status = table.Column<int>(type: "int", nullable: false),
                Inventory = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                Machines = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                Diagnostics = table.Column<byte[]>(type: "varbinary(max)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EsxiStates", x => x.DeviceId)
                    .Annotation("SqlServer:Clustered", true);
            });

        migrationBuilder.CreateTable(
            name: "EsxiReadings",
            schema: "agent",
            columns: table => new
            {
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                CpuPercent = table.Column<double>(type: "float", nullable: true),
                MemoryUsedBytes = table.Column<long>(type: "bigint", nullable: true),
                Traffic = table.Column<byte[]>(type: "varbinary(max)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EsxiReadings", x => x.RowId)
                    .Annotation("SqlServer:Clustered", true);
                table.ForeignKey(
                    name: "FK_EsxiReadings_EsxiStates_DeviceId",
                    column: x => x.DeviceId,
                    principalSchema: "agent",
                    principalTable: "EsxiStates",
                    principalColumn: "DeviceId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_EsxiReadings_DeviceId_OccurredAt",
            schema: "agent",
            table: "EsxiReadings",
            columns: new[] { "DeviceId", "OccurredAt" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_EsxiReadings_OccurredAt",
            schema: "agent",
            table: "EsxiReadings",
            column: "OccurredAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "EsxiReadings",
            schema: "agent");

        migrationBuilder.DropTable(
            name: "EsxiStates",
            schema: "agent");
    }
}
