using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MetricContextReuse : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "ContentHash",
                schema: "service",
                table: "MetricContexts",
                type: "binary(32)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MetricContexts_ServiceId_ContentHash",
                schema: "service",
                table: "MetricContexts",
                columns: new[] { "ServiceId", "ContentHash" },
                filter: "[ContentHash] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MetricContexts_ServiceId_ContentHash",
                schema: "service",
                table: "MetricContexts");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                schema: "service",
                table: "MetricContexts");
        }
    }
}
