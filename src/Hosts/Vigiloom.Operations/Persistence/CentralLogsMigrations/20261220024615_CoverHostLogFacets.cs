using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.CentralLogsMigrations;

/// <inheritdoc />
public partial class _20261220024615_CoverHostLogFacets : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_HostLogs_ReceivedAt_RowId",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.CreateIndex(
            name: "IX_HostLogs_ReceivedAt_RowId",
            schema: "logs",
            table: "HostLogs",
            columns: new[] { "ReceivedAt", "RowId" })
            .Annotation("SqlServer:DataCompression", DataCompressionType.Page)
            .Annotation("SqlServer:Include", new[] { "SourceKind", "Channel", "Provider", "SourceId", "SourceName", "Level", "EventId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_HostLogs_ReceivedAt_RowId",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.CreateIndex(
            name: "IX_HostLogs_ReceivedAt_RowId",
            schema: "logs",
            table: "HostLogs",
            columns: new[] { "ReceivedAt", "RowId" });
    }
}
