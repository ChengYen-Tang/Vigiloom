using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SupportCompressedRollupPayloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "UncompressedPayloadBytes",
                schema: "service",
                table: "MetricRollupSeries",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [service].[MetricRollupSeries] WHERE [ResultVersion] = 2 AND [UncompressedPayloadBytes] IS NOT NULL AND ([ResultPayload] IS NULL OR [UncompressedPayloadBytes] < 1 OR [UncompressedPayloadBytes] > 16777216))
                    THROW 51000, 'A compressed metric result has invalid length metadata.', 1;
                UPDATE [service].[MetricRollupSeries]
                    SET [ResultPayload] = DECOMPRESS([ResultPayload])
                    WHERE [ResultVersion] = 2 AND [UncompressedPayloadBytes] IS NOT NULL;
                IF EXISTS (SELECT 1 FROM [service].[MetricRollupSeries] WHERE [ResultVersion] = 2 AND [UncompressedPayloadBytes] IS NOT NULL AND DATALENGTH([ResultPayload]) <> [UncompressedPayloadBytes])
                    THROW 51000, 'A compressed metric result has an unexpected length.', 1;
                UPDATE [service].[MetricRollupSeries] SET [ResultVersion] = 1 WHERE [ResultVersion] = 2 AND [UncompressedPayloadBytes] IS NOT NULL;
                """);
            migrationBuilder.DropColumn(
                name: "UncompressedPayloadBytes",
                schema: "service",
                table: "MetricRollupSeries");
        }
    }
}
