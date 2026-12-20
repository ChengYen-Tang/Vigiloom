using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261219182712_HostMetricPoints : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TYPE [agent].[HostMetricPoints] AS TABLE (
            [MessageId] uniqueidentifier NOT NULL,
            [Ordinal] int NOT NULL,
            [OccurredAt] datetimeoffset(7) NOT NULL,
            [Kind] int NOT NULL,
            [Source] nvarchar(128) NOT NULL,
            [Dimension] nvarchar(256) NULL,
            [Value] float NOT NULL
        );
        """);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TYPE [agent].[HostMetricPoints];");
}
