using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.CentralLogsMigrations;

/// <inheritdoc />
public partial class _20261222103645_WindowsEventLayouts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "EventValues",
            schema: "logs",
            table: "HostLogs",
            type: "varchar(max)",
            nullable: true,
            collation: "Latin1_General_100_CI_AS_SC_UTF8");

        migrationBuilder.AddColumn<long>(
            name: "LayoutId",
            schema: "logs",
            table: "HostLogs",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "EventLayouts",
            schema: "logs",
            columns: table => new
            {
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                Digest = table.Column<string>(type: "char(64)", nullable: false),
                Pattern = table.Column<string>(type: "nvarchar(max)", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EventLayouts", x => x.RowId)
                    .Annotation("SqlServer:Clustered", true);
            });

        migrationBuilder.CreateIndex(
            name: "IX_HostLogs_LayoutId",
            schema: "logs",
            table: "HostLogs",
            column: "LayoutId",
            filter: "[LayoutId] IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "CK_HostLogs_Layout",
            schema: "logs",
            table: "HostLogs",
            sql: "([LayoutId] IS NULL AND [EventValues] IS NULL) OR\n([LayoutId] IS NOT NULL AND [EventValues] IS NOT NULL AND [SourceKind] = 1 AND [GapReason] IS NULL AND DATALENGTH([Content]) = 0)");

        migrationBuilder.CreateIndex(
            name: "IX_EventLayouts_Digest",
            schema: "logs",
            table: "EventLayouts",
            column: "Digest",
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_HostLogs_EventLayouts_LayoutId",
            schema: "logs",
            table: "HostLogs",
            column: "LayoutId",
            principalSchema: "logs",
            principalTable: "EventLayouts",
            principalColumn: "RowId",
            onDelete: ReferentialAction.Restrict);

        // Only needed for literal searches spanning XML markup and for rollback.
        migrationBuilder.Sql("""
            CREATE FUNCTION logs.ExpandWindowsEvent(@pattern nvarchar(max), @fields nvarchar(max))
            RETURNS nvarchar(max)
            AS
            BEGIN
                DECLARE @xml nvarchar(max) = N'', @p int = 1, @v int = 1, @slot int, @term int;
                SET @fields = @fields + NCHAR(31);
                SET @slot = CHARINDEX(NCHAR(31), @pattern COLLATE Latin1_General_100_BIN2, @p);
                WHILE @slot > 0
                BEGIN
                    SET @term = CHARINDEX(NCHAR(31), @fields COLLATE Latin1_General_100_BIN2, @v);
                    SET @xml = @xml + SUBSTRING(@pattern COLLATE Latin1_General_100_BIN2, @p, @slot - @p)
                        + SUBSTRING(@fields COLLATE Latin1_General_100_BIN2, @v, @term - @v);
                    SET @p = @slot + 1;
                    SET @v = @term + 1;
                    SET @slot = CHARINDEX(NCHAR(31), @pattern COLLATE Latin1_General_100_BIN2, @p);
                END
                RETURN @xml + SUBSTRING(@pattern COLLATE Latin1_General_100_BIN2, @p, 2147483647);
            END
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE h SET Content = logs.ExpandWindowsEvent(l.Pattern, h.EventValues), LayoutId = NULL, EventValues = NULL
            FROM logs.HostLogs h JOIN logs.EventLayouts l ON l.RowId=h.LayoutId;
            DROP FUNCTION logs.ExpandWindowsEvent;
            """);

        migrationBuilder.DropForeignKey(
            name: "FK_HostLogs_EventLayouts_LayoutId",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.DropTable(
            name: "EventLayouts",
            schema: "logs");

        migrationBuilder.DropIndex(
            name: "IX_HostLogs_LayoutId",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.DropCheckConstraint(
            name: "CK_HostLogs_Layout",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.DropColumn(
            name: "EventValues",
            schema: "logs",
            table: "HostLogs");

        migrationBuilder.DropColumn(
            name: "LayoutId",
            schema: "logs",
            table: "HostLogs");
    }
}
