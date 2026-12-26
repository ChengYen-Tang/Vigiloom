using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261225161428_CoverDeviceMetricRegistrations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_HostInboxStates_DeviceId_DeviceGeneration",
            schema: "agent",
            table: "HostInboxStates",
            columns: new[] { "DeviceId", "DeviceGeneration" })
            .Annotation("SqlServer:Include", new[] { "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_HostInboxStates_DeviceId_DeviceGeneration",
            schema: "agent",
            table: "HostInboxStates");
    }
}
