using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

public partial class ComputeHostRollupKeys : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => ReplaceKeys(migrationBuilder, persisted: false);

    protected override void Down(MigrationBuilder migrationBuilder) => ReplaceKeys(migrationBuilder, persisted: true);

    private static void ReplaceKeys(MigrationBuilder migrationBuilder, bool persisted)
    {
        string storage = persisted ? " PERSISTED" : "";
        migrationBuilder.Sql($"""
            DROP INDEX [IX_HostMetricRollups_AgentId_Kind_WindowStart_SourceBytes_DimensionBytes] ON [agent].[HostMetricRollups];
            ALTER TABLE [agent].[HostMetricRollups] DROP COLUMN [SourceBytes], [DimensionBytes];
            ALTER TABLE [agent].[HostMetricRollups] ADD [SourceBytes] AS CONVERT(varbinary(256), [Source]){storage},
                [DimensionBytes] AS CONVERT(varbinary(512), [Dimension]){storage};
            CREATE UNIQUE INDEX [IX_HostMetricRollups_AgentId_Kind_WindowStart_SourceBytes_DimensionBytes]
                ON [agent].[HostMetricRollups] ([AgentId], [Kind], [WindowStart], [SourceBytes], [DimensionBytes])
                WITH (DATA_COMPRESSION = PAGE);
            ALTER INDEX [PK_HostMetricRollups] ON [agent].[HostMetricRollups] REBUILD WITH (DATA_COMPRESSION = PAGE);
            """);
    }
}
