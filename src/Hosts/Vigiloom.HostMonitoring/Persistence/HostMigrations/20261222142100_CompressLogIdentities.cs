using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261222142100_CompressLogIdentities : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX ALL ON agent.HostLogMessageIds REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX ALL ON agent.HostLogMessageIds REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
    }
}
