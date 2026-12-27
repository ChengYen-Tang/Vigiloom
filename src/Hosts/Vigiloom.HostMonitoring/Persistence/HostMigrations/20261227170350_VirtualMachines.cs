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
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "VmInventories",
            schema: "agent");
    }
}
