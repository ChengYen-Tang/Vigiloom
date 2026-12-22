using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222141612_ShareWindowsEvidence : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DECLARE @last bigint = 0, @end bigint = (SELECT MAX(RowId) FROM security.AdvisoryImportPages);
            WHILE @last < @end
            BEGIN
                DECLARE @next bigint = (SELECT MAX(RowId) FROM
                    (SELECT TOP (16) RowId FROM security.AdvisoryImportPages WHERE RowId > @last AND RowId <= @end ORDER BY RowId) r);
                UPDATE security.AdvisoryImportPages SET Payload = COMPRESS(Payload)
                WHERE RowId > @last AND RowId <= @next AND Digest = HASHBYTES('SHA2_256', Payload)
                  AND SUBSTRING(Payload, 1, 3) <> 0x1F8B08 AND DATALENGTH(COMPRESS(Payload)) < DATALENGTH(Payload);
                SET @last = @next;
            END
            """, suppressTransaction: true);
        migrationBuilder.Sql("ALTER INDEX ALL ON security.MsrcProductIndexes REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");
        migrationBuilder.AddColumn<long>(
            name: "WindowsEvidenceId",
            schema: "security",
            table: "VulnerabilityEvaluations",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "WindowsFindingEvidence",
            schema: "security",
            columns: table => new
            {
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                Content = table.Column<string>(type: "nvarchar(max)", maxLength: 8192, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WindowsFindingEvidence", x => x.RowId)
                    .Annotation("SqlServer:Clustered", true);
            });

        migrationBuilder.Sql(Normalize);
        migrationBuilder.DropColumn(
            name: "WindowsEvidence",
            schema: "security",
            table: "VulnerabilityEvaluations");

        migrationBuilder.CreateIndex(
            name: "IX_VulnerabilityEvaluations_WindowsEvidenceId",
            schema: "security",
            table: "VulnerabilityEvaluations",
            column: "WindowsEvidenceId");

        migrationBuilder.AddForeignKey(
            name: "FK_VulnerabilityEvaluations_WindowsFindingEvidence_WindowsEvidenceId",
            schema: "security",
            table: "VulnerabilityEvaluations",
            column: "WindowsEvidenceId",
            principalSchema: "security",
            principalTable: "WindowsFindingEvidence",
            principalColumn: "RowId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER INDEX ALL ON security.MsrcProductIndexes REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
        migrationBuilder.AddColumn<string>(
            name: "WindowsEvidence",
            schema: "security",
            table: "VulnerabilityEvaluations",
            type: "nvarchar(max)",
            maxLength: 8192,
            nullable: true);
        migrationBuilder.Sql("""
            UPDATE e SET WindowsEvidence = w.Content
            FROM security.VulnerabilityEvaluations e JOIN security.WindowsFindingEvidence w ON w.RowId = e.WindowsEvidenceId;
            """);
        migrationBuilder.DropForeignKey(
            name: "FK_VulnerabilityEvaluations_WindowsFindingEvidence_WindowsEvidenceId",
            schema: "security",
            table: "VulnerabilityEvaluations");

        migrationBuilder.DropTable(
            name: "WindowsFindingEvidence",
            schema: "security");

        migrationBuilder.DropIndex(
            name: "IX_VulnerabilityEvaluations_WindowsEvidenceId",
            schema: "security",
            table: "VulnerabilityEvaluations");

        migrationBuilder.DropColumn(
            name: "WindowsEvidenceId",
            schema: "security",
            table: "VulnerabilityEvaluations");
    }

    internal const string Normalize = """
        SELECT RowId, HASHBYTES('SHA2_256', WindowsEvidence) AS Digest
        INTO #Evidence FROM security.VulnerabilityEvaluations WHERE WindowsEvidence IS NOT NULL;
        CREATE CLUSTERED INDEX IX_Evidence ON #Evidence(Digest);
        INSERT INTO security.WindowsFindingEvidence(Content)
            SELECT e.WindowsEvidence FROM (SELECT MIN(RowId) Id FROM #Evidence GROUP BY Digest) k
            JOIN security.VulnerabilityEvaluations e ON e.RowId = k.Id;

        SELECT RowId, HASHBYTES('SHA2_256', Content) AS Digest INTO #Stored FROM security.WindowsFindingEvidence;
        CREATE UNIQUE CLUSTERED INDEX IX_Stored ON #Stored(Digest);
        UPDATE e SET WindowsEvidenceId = w.RowId
        FROM security.VulnerabilityEvaluations e JOIN #Evidence d ON d.RowId = e.RowId
        JOIN #Stored s ON s.Digest = d.Digest JOIN security.WindowsFindingEvidence w ON w.RowId = s.RowId
        WHERE DATALENGTH(w.Content) = DATALENGTH(e.WindowsEvidence)
          AND CONVERT(varbinary(max), w.Content) = CONVERT(varbinary(max), e.WindowsEvidence);
        IF EXISTS (SELECT 1 FROM security.VulnerabilityEvaluations WHERE WindowsEvidence IS NOT NULL AND WindowsEvidenceId IS NULL)
            THROW 51000, 'Windows evaluation evidence failed verification.', 1;
        DROP TABLE #Evidence, #Stored;
        """;
}
