using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226032604_IndexSecurityTimeline : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_TimelineRecords_Security",
            schema: "operations",
            table: "TimelineRecords",
            columns: new[] { "ResourceId", "Time", "Source", "RowId" },
            descending: new[] { false, true, false, true },
            filter: "[Source] IN (N'integrity', N'sigma', N'vulnerability', N'baseline', N'ioc', N'yara')")
            .Annotation("SqlServer:DataCompression", DataCompressionType.Page)
            .Annotation("SqlServer:Include", new[] { "ResourceKind" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_TimelineRecords_Security",
            schema: "operations",
            table: "TimelineRecords");
    }
}
