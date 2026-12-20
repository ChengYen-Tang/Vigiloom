using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261219184333_CompressEvaluationHistory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER INDEX ALL ON [security].[VulnerabilityEvaluations] REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER INDEX ALL ON [security].[VulnerabilityEvaluations] REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
}
