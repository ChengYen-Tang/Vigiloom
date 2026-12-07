using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemovePublicationAlias : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Services_IsPublic_PublicDisplayName_RowId",
                schema: "service",
                table: "Services");

            migrationBuilder.DropColumn(
                name: "PublicDisplayName",
                schema: "service",
                table: "Services");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PublicDisplayName",
                schema: "service",
                table: "Services",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE [service].[Services] SET [PublicDisplayName] = [DisplayName] WHERE [IsPublic] = 1;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Services_IsPublic_PublicDisplayName_RowId",
                schema: "service",
                table: "Services",
                columns: new[] { "IsPublic", "PublicDisplayName", "RowId" });
        }
    }
}
