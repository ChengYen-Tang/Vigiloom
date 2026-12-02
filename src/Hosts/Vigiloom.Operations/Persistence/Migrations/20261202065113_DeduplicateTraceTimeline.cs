using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DeduplicateTraceTimeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "TraceId",
                schema: "operations",
                table: "TimelineRecords",
                type: "binary(16)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TimelineRecords_ResourceId_TraceId",
                schema: "operations",
                table: "TimelineRecords",
                columns: new[] { "ResourceId", "TraceId" },
                unique: true,
                filter: "[TraceId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TimelineRecords_ResourceId_TraceId",
                schema: "operations",
                table: "TimelineRecords");

            migrationBuilder.DropColumn(
                name: "TraceId",
                schema: "operations",
                table: "TimelineRecords");
        }
    }
}
