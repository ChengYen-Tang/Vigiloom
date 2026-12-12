using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PreserveDeletedDeviceAudits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_IntegrityScopeAudits_IntegrityScopes_ScopeId",
                schema: "security",
                table: "IntegrityScopeAudits");

            migrationBuilder.DropForeignKey(
                name: "FK_InventorySettingAudits_InventorySettings_SettingId",
                schema: "security",
                table: "InventorySettingAudits");

            migrationBuilder.DropIndex(
                name: "IX_InventorySettingAudits_SettingId",
                schema: "security",
                table: "InventorySettingAudits");

            migrationBuilder.DropIndex(
                name: "IX_IntegrityScopeAudits_ScopeId",
                schema: "security",
                table: "IntegrityScopeAudits");

            migrationBuilder.CreateTable(
                name: "DeletedDevices",
                schema: "security",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeletedDevices", x => x.DeviceId)
                        .Annotation("SqlServer:Clustered", true);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM security.DeletedDevices)
                    THROW 51000, 'Cannot restore security audit foreign keys or remove deletion protection after a device has been deleted.', 1;
                """);

            migrationBuilder.DropTable(
                name: "DeletedDevices",
                schema: "security");

            migrationBuilder.CreateIndex(
                name: "IX_InventorySettingAudits_SettingId",
                schema: "security",
                table: "InventorySettingAudits",
                column: "SettingId");

            migrationBuilder.CreateIndex(
                name: "IX_IntegrityScopeAudits_ScopeId",
                schema: "security",
                table: "IntegrityScopeAudits",
                column: "ScopeId");

            migrationBuilder.AddForeignKey(
                name: "FK_IntegrityScopeAudits_IntegrityScopes_ScopeId",
                schema: "security",
                table: "IntegrityScopeAudits",
                column: "ScopeId",
                principalSchema: "security",
                principalTable: "IntegrityScopes",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_InventorySettingAudits_InventorySettings_SettingId",
                schema: "security",
                table: "InventorySettingAudits",
                column: "SettingId",
                principalSchema: "security",
                principalTable: "InventorySettings",
                principalColumn: "Id");
        }
    }
}
