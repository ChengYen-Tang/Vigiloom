using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.CentralLogsMigrations;

/// <inheritdoc />
public partial class _20261217165804_CompressHostLogs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM sys.partitions WHERE object_id = OBJECT_ID(N'logs.HostLogs')
                       AND index_id = 1 AND data_compression <> 2)
                ALTER INDEX [PK_HostLogs] ON [logs].[HostLogs] REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX [PK_HostLogs] ON [logs].[HostLogs] REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
    }
}
