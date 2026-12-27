using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261227170350_VirtualMachines : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "VmInventories",
            schema: "agent",
            columns: table => new
            {
                AgentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Snapshot = table.Column<byte[]>(type: "varbinary(max)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_VmInventories", x => x.AgentId);
            });

        migrationBuilder.CreateTable(
            name: "VmSamples",
            schema: "agent",
            columns: table => new
            {
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                AgentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                VmId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                CpuPercent = table.Column<double>(type: "float", nullable: true),
                MemoryBytes = table.Column<long>(type: "bigint", nullable: true),
                ReceiveBytesPerSecond = table.Column<double>(type: "float", nullable: true),
                SendBytesPerSecond = table.Column<double>(type: "float", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_VmSamples", x => x.RowId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_VmSamples_AgentId_VmId_At",
            schema: "agent",
            table: "VmSamples",
            columns: new[] { "AgentId", "VmId", "At" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_VmSamples_At",
            schema: "agent",
            table: "VmSamples",
            column: "At");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "VmInventories",
            schema: "agent");

        migrationBuilder.DropTable(
            name: "VmSamples",
            schema: "agent");
    }
}
