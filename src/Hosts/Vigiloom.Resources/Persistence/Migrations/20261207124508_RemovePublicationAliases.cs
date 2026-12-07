using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Resources.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemovePublicationAliases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Groups_IsPublic_PublicDisplayName_RowId",
                schema: "resources",
                table: "Groups");

            migrationBuilder.DropIndex(
                name: "IX_Devices_IsPublic_PublicDisplayName_RowId",
                schema: "resources",
                table: "Devices");

            migrationBuilder.DropIndex(
                name: "IX_ApplicationServices_IsPublic_PublicDisplayName_RowId",
                schema: "resources",
                table: "ApplicationServices");

            migrationBuilder.DropColumn(
                name: "PublicDisplayName",
                schema: "resources",
                table: "Groups");

            migrationBuilder.DropColumn(
                name: "PublicDisplayName",
                schema: "resources",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "PublicDisplayName",
                schema: "resources",
                table: "ApplicationServices");

            migrationBuilder.CreateIndex(
                name: "IX_Groups_IsPublic_Name_RowId",
                schema: "resources",
                table: "Groups",
                columns: new[] { "IsPublic", "Name", "RowId" });

            migrationBuilder.CreateIndex(
                name: "IX_Devices_IsPublic_Name_RowId",
                schema: "resources",
                table: "Devices",
                columns: new[] { "IsPublic", "Name", "RowId" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationServices_IsPublic_DisplayName_RowId",
                schema: "resources",
                table: "ApplicationServices",
                columns: new[] { "IsPublic", "DisplayName", "RowId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Groups_IsPublic_Name_RowId",
                schema: "resources",
                table: "Groups");

            migrationBuilder.DropIndex(
                name: "IX_Devices_IsPublic_Name_RowId",
                schema: "resources",
                table: "Devices");

            migrationBuilder.DropIndex(
                name: "IX_ApplicationServices_IsPublic_DisplayName_RowId",
                schema: "resources",
                table: "ApplicationServices");

            migrationBuilder.AddColumn<string>(
                name: "PublicDisplayName",
                schema: "resources",
                table: "Groups",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PublicDisplayName",
                schema: "resources",
                table: "Devices",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PublicDisplayName",
                schema: "resources",
                table: "ApplicationServices",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE [resources].[Groups] SET [PublicDisplayName] = [Name] WHERE [IsPublic] = 1;
                UPDATE [resources].[Devices] SET [PublicDisplayName] = [Name] WHERE [IsPublic] = 1;
                UPDATE [resources].[ApplicationServices] SET [PublicDisplayName] = [DisplayName] WHERE [IsPublic] = 1;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Groups_IsPublic_PublicDisplayName_RowId",
                schema: "resources",
                table: "Groups",
                columns: new[] { "IsPublic", "PublicDisplayName", "RowId" });

            migrationBuilder.CreateIndex(
                name: "IX_Devices_IsPublic_PublicDisplayName_RowId",
                schema: "resources",
                table: "Devices",
                columns: new[] { "IsPublic", "PublicDisplayName", "RowId" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationServices_IsPublic_PublicDisplayName_RowId",
                schema: "resources",
                table: "ApplicationServices",
                columns: new[] { "IsPublic", "PublicDisplayName", "RowId" });
        }
    }
}
