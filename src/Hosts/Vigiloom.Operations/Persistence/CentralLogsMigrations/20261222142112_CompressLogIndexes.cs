using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.CentralLogsMigrations;

/// <inheritdoc />
public partial class _20261222142112_CompressLogIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_MessageId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_ReceivedAt_RowId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_SourceId_OccurredAt_RowId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_SourceId_ReceivedAt_RowId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_LayoutId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_MessageId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_ReceivedAt_RowId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_SourceId_OccurredAt_RowId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_AgentId_SourceId_ReceivedAt_RowId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
        migrationBuilder.Sql("ALTER INDEX IX_HostLogs_LayoutId ON logs.HostLogs REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
    }
}
