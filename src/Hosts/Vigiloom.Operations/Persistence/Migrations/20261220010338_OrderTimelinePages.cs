using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220010338_OrderTimelinePages : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_TimelineRecords_Time_RowId",
            schema: "operations",
            table: "TimelineRecords");

        migrationBuilder.CreateIndex(
            name: "IX_TimelineRecords_Time_Source_RowId",
            schema: "operations",
            table: "TimelineRecords",
            columns: new[] { "Time", "Source", "RowId" },
            descending: new[] { true, false, true })
            .Annotation("SqlServer:DataCompression", DataCompressionType.Page)
            .Annotation("SqlServer:Include", new[] { "ResourceKind", "ResourceId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_TimelineRecords_Time_Source_RowId",
            schema: "operations",
            table: "TimelineRecords");

        migrationBuilder.CreateIndex(
            name: "IX_TimelineRecords_Time_RowId",
            schema: "operations",
            table: "TimelineRecords",
            columns: new[] { "Time", "RowId" });
    }
}
