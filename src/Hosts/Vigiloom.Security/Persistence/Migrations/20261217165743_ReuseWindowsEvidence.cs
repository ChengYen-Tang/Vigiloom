using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261217165743_ReuseWindowsEvidence : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "LastEvidenceRunId",
            schema: "security",
            table: "VulnerabilityFindings",
            type: "uniqueidentifier",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM [security].[VulnerabilityFindings] WHERE [LastEvidenceRunId] IS NOT NULL)
                THROW 50001, 'Rebuild current vulnerability evidence before downgrade.', 1;
            """);
        migrationBuilder.DropColumn(
            name: "LastEvidenceRunId",
            schema: "security",
            table: "VulnerabilityFindings");
    }
}
