using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.CentralLogsMigrations
{
    /// <inheritdoc />
    public partial class HostLogSecurityReferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HostLogSecurityReferences",
                schema: "logs",
                columns: table => new
                {
                    DeliveryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AgentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLogSecurityReferences", x => new { x.DeliveryId, x.AgentId, x.MessageId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_HostLogSecurityReferences_AgentId_MessageId",
                schema: "logs",
                table: "HostLogSecurityReferences",
                columns: new[] { "AgentId", "MessageId" });

            // A dispatched Temporal workflow can still be waiting for Security even when its outbox row is complete.
            migrationBuilder.Sql("""
                IF OBJECT_ID(N'[scheduling].[Outbox]', N'U') IS NOT NULL
                BEGIN
                    INSERT INTO [logs].[HostLogSecurityReferences] ([DeliveryId], [AgentId], [MessageId])
                    SELECT DISTINCT o.[MessageId], d.[AgentId], TRY_CONVERT(uniqueidentifier, item.[value])
                    FROM [scheduling].[Outbox] AS o
                    CROSS APPLY OPENJSON(CASE WHEN ISJSON(o.[Payload]) = 1 THEN o.[Payload] ELSE N'{}' END)
                        WITH ([kind] nvarchar(128) '$.Work.Kind', [body] nvarchar(max) '$.Work.Payload') AS w
                    CROSS APPLY OPENJSON(CASE WHEN ISJSON(w.[body]) = 1 THEN w.[body] ELSE N'{}' END)
                        WITH ([AgentId] uniqueidentifier '$.AgentId', [ids] nvarchar(max) '$.MessageIds' AS JSON) AS d
                    CROSS APPLY OPENJSON(CASE WHEN ISJSON(d.[ids]) = 1 THEN d.[ids] ELSE N'[]' END) AS item
                    INNER JOIN [logs].[HostLogs] AS h ON h.[AgentId] = d.[AgentId] AND h.[MessageId] = TRY_CONVERT(uniqueidentifier, item.[value])
                    WHERE o.[MessageType] = N'temporal.service-work'
                      AND w.[kind] IN (N'agent.host-log.received.v1', N'agent.host-log.ioc.v1', N'agent.host-log.analysis.v2')
                      AND d.[AgentId] IS NOT NULL AND TRY_CONVERT(uniqueidentifier, item.[value]) IS NOT NULL;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HostLogSecurityReferences",
                schema: "logs");
        }
    }
}
