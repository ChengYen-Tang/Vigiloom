using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FenceDeletedDevices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RemainingNotificationIds",
                schema: "operations",
                table: "LineDeliveries",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DeletedDevices",
                schema: "operations",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeletedDevices", x => x.DeviceId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM operations.DeletedDevices WITH (TABLOCKX,HOLDLOCK))
                    OR EXISTS (SELECT 1 FROM operations.LineDeliveries WITH (TABLOCKX,HOLDLOCK) WHERE RemainingNotificationIds IS NOT NULL)
                    THROW 51000, 'Cannot remove deletion protection or recorded notification ownership after history has been removed.', 1;
                """);

            migrationBuilder.DropTable(
                name: "DeletedDevices",
                schema: "operations");

            migrationBuilder.DropColumn(
                name: "RemainingNotificationIds",
                schema: "operations",
                table: "LineDeliveries");
        }
    }
}
