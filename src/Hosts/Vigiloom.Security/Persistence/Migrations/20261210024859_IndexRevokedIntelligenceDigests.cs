using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class IndexRevokedIntelligenceDigests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_IntelligenceRevisions_RevokedDigest",
            schema: "security",
            table: "IntelligenceRevisions",
            columns: ["SourceId", "Digest"],
            filter: "[Revoked] = 1")
            .Annotation("SqlServer:Clustered", false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_IntelligenceRevisions_RevokedDigest",
            schema: "security",
            table: "IntelligenceRevisions");
    }
}
