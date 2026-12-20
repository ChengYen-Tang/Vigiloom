using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220023939_IndexHostLogOwnership : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_TimelineRecords_ResourceId_LocalLogRowId",
            schema: "operations",
            table: "TimelineRecords",
            columns: new[] { "ResourceId", "LocalLogRowId" },
            filter: "[Source] = N'host-log' AND [LocalLogRowId] IS NOT NULL")
            .Annotation("SqlServer:DataCompression", DataCompressionType.Page);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_TimelineRecords_ResourceId_LocalLogRowId",
            schema: "operations",
            table: "TimelineRecords");
    }
}
