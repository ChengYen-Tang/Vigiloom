using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222142050_CompactIncidentEvidence : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DECLARE @last bigint = 0, @end bigint = (SELECT MAX(RowId) FROM service.IncidentEvidence);
            WHILE @last < @end
            BEGIN
                DECLARE @next bigint = (SELECT MAX(RowId) FROM
                    (SELECT TOP (256) RowId FROM service.IncidentEvidence WHERE RowId > @last AND RowId <= @end ORDER BY RowId) r);
                UPDATE service.IncidentEvidence SET Payload = COMPRESS(Payload)
                WHERE RowId > @last AND RowId <= @next AND Signal <> 0 AND DATALENGTH(Payload) BETWEEN 32 AND 4194304
                  AND SUBSTRING(Payload, 1, 3) <> 0x1F8B08 AND DATALENGTH(COMPRESS(Payload)) < DATALENGTH(Payload);
                SET @last = @next;
            END
            """, suppressTransaction: true);
        migrationBuilder.Sql("ALTER INDEX ALL ON service.HealthObservations REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("UPDATE service.IncidentEvidence SET Payload = DECOMPRESS(Payload) WHERE Signal <> 0 AND SUBSTRING(Payload,1,3) = 0x1F8B08;");
        migrationBuilder.Sql("ALTER INDEX ALL ON service.HealthObservations REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
    }
}
