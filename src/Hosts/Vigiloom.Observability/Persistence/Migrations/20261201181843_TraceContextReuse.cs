using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TraceContextReuse : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TraceContexts_ServiceId",
                schema: "service",
                table: "TraceContexts");

            migrationBuilder.AddColumn<byte[]>(
                name: "ContentHash",
                schema: "service",
                table: "TraceContexts",
                type: "binary(32)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TraceContexts_ServiceId_ContentHash",
                schema: "service",
                table: "TraceContexts",
                columns: new[] { "ServiceId", "ContentHash" },
                filter: "[ContentHash] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TraceContexts_ServiceId_ContentHash",
                schema: "service",
                table: "TraceContexts");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                schema: "service",
                table: "TraceContexts");

            migrationBuilder.CreateIndex(
                name: "IX_TraceContexts_ServiceId",
                schema: "service",
                table: "TraceContexts",
                column: "ServiceId");
        }
    }
}
