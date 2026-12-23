using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222142106_CompressTimelineIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX IX_TimelineRecords_MessageId ON operations.TimelineRecords REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_TimelineRecords_ResourceId_Time_RowId ON operations.TimelineRecords REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX IX_TimelineRecords_MessageId ON operations.TimelineRecords REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_TimelineRecords_ResourceId_Time_RowId ON operations.TimelineRecords REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
    }
}
