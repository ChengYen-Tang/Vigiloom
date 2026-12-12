using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261209204105_CoverAgentReceiptUsage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE UNIQUE NONCLUSTERED INDEX [IX_ReceivedBatches_AgentId_BatchId]
        ON [agent].[ReceivedBatches] ([AgentId], [BatchId]) INCLUDE ([ByteCount])
        WITH (DROP_EXISTING = ON);
        """);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE UNIQUE NONCLUSTERED INDEX [IX_ReceivedBatches_AgentId_BatchId]
        ON [agent].[ReceivedBatches] ([AgentId], [BatchId])
        WITH (DROP_EXISTING = ON);
        """);
}
