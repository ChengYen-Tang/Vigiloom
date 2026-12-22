using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.CentralLogsMigrations;

/// <inheritdoc />
public partial class _20261222133506_CompactLinuxLogs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_HostLogs_Layout",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.AddCheckConstraint(
            name: "CK_HostLogs_Layout",
            schema: "logs",
            table: "HostLogs",
            sql: "([LayoutId] IS NULL AND [EventValues] IS NULL) OR\n([EventValues] IS NOT NULL AND [GapReason] IS NULL AND DATALENGTH([Content]) = 0 AND\n(([SourceKind] = 1 AND [LayoutId] IS NOT NULL) OR ([SourceKind] IN (2, 3) AND [LayoutId] IS NULL)))");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE logs.HostLogs
            SET Content = CASE WHEN SourceKind = 2 THEN
                REPLACE(REPLACE(CONVERT(nvarchar(max), EventValues) COLLATE Latin1_General_100_BIN2,
                    NCHAR(31), N'{"Encoding":"utf8","Value":"'), NCHAR(30), N'{"Encoding":"base64","Value":"')
                ELSE CONVERT(nvarchar(max), EventValues) END,
                EventValues = NULL
            WHERE SourceKind IN (2, 3) AND LayoutId IS NULL AND EventValues IS NOT NULL;
            """);

        migrationBuilder.DropCheckConstraint(
            name: "CK_HostLogs_Layout",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.AddCheckConstraint(
            name: "CK_HostLogs_Layout",
            schema: "logs",
            table: "HostLogs",
            sql: "([LayoutId] IS NULL AND [EventValues] IS NULL) OR\n([LayoutId] IS NOT NULL AND [EventValues] IS NOT NULL AND [SourceKind] = 1 AND [GapReason] IS NULL AND DATALENGTH([Content]) = 0)");
    }
}
