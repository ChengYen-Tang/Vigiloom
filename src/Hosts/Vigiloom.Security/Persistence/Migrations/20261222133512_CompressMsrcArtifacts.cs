using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222133512_CompressMsrcArtifacts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "OriginalLength",
            schema: "security",
            table: "MsrcArtifacts",
            type: "int",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_MsrcArtifacts_OriginalLength",
            schema: "security",
            table: "MsrcArtifacts",
            sql: "[OriginalLength] IS NULL OR [OriginalLength] BETWEEN 1 AND 67108864");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE security.MsrcArtifacts SET Content = DECOMPRESS(Content), OriginalLength = NULL
            WHERE OriginalLength IS NOT NULL;
            """);

        migrationBuilder.DropCheckConstraint(
            name: "CK_MsrcArtifacts_OriginalLength",
            schema: "security",
            table: "MsrcArtifacts");

        migrationBuilder.DropColumn(
            name: "OriginalLength",
            schema: "security",
            table: "MsrcArtifacts");
    }
}
