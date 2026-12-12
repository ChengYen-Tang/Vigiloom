using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrackTraceFailureInstances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TraceFailureInstances",
                schema: "operations",
                columns: table => new
                {
                    TimelineRowId = table.Column<long>(type: "bigint", nullable: false),
                    InstanceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TraceFailureInstances", x => new { x.TimelineRowId, x.InstanceId })
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_TraceFailureInstances_TimelineRecords_TimelineRowId",
                        column: x => x.TimelineRowId,
                        principalSchema: "operations",
                        principalTable: "TimelineRecords",
                        principalColumn: "RowId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TraceFailureInstances_InstanceId",
                schema: "operations",
                table: "TraceFailureInstances",
                column: "InstanceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TraceFailureInstances",
                schema: "operations");
        }
    }
}
