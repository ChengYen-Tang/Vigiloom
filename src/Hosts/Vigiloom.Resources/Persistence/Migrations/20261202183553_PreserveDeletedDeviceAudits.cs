using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Resources.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PreserveDeletedDeviceAudits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DeviceAudits_Devices_DeviceId",
                schema: "resources",
                table: "DeviceAudits");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM resources.DeviceAudits a WHERE NOT EXISTS
                    (SELECT 1 FROM resources.Devices d WHERE d.Id=a.DeviceId))
                    THROW 51000, 'Cannot restore the device foreign key while retained audits reference deleted devices.', 1;
                """);
            migrationBuilder.AddForeignKey(
                name: "FK_DeviceAudits_Devices_DeviceId",
                schema: "resources",
                table: "DeviceAudits",
                column: "DeviceId",
                principalSchema: "resources",
                principalTable: "Devices",
                principalColumn: "Id");
        }
    }
}
