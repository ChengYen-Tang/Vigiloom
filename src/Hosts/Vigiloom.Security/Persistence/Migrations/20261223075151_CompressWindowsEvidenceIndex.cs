using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261223075151_CompressWindowsEvidenceIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER INDEX [IX_VulnerabilityEvaluations_WindowsEvidenceId] ON [security].[VulnerabilityEvaluations] REBUILD WITH (DATA_COMPRESSION = PAGE, MAXDOP = 2);");

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER INDEX [IX_VulnerabilityEvaluations_WindowsEvidenceId] ON [security].[VulnerabilityEvaluations] REBUILD WITH (DATA_COMPRESSION = NONE, MAXDOP = 2);");
}
