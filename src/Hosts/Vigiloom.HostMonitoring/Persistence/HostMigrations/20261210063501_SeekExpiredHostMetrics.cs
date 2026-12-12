using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261210063501_SeekExpiredHostMetrics : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE NONCLUSTERED INDEX [IX_HostMetrics_Retention]
        ON [agent].[HostMetrics] ([OccurredAt], [RowId])
        WITH (DROP_EXISTING = ON, DATA_COMPRESSION = PAGE);
        """);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE NONCLUSTERED INDEX [IX_HostMetrics_Retention]
        ON [agent].[HostMetrics] ([OccurredAt], [RowId])
        WHERE [Aggregated] = 1
        WITH (DROP_EXISTING = ON, DATA_COMPRESSION = PAGE);
        """);
}
