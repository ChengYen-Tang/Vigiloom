using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class FingerprintReviewedSignatureFiles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<byte[]>(
            name: "ContentFingerprint",
            schema: "security",
            table: "SignatureFiles",
            type: "binary(32)",
            nullable: true,
            computedColumnSql: "CASE WHEN [Path] IN (N'LICENSE', N'README.md', N'iocs/hash-iocs.txt', N'iocs/c2-iocs.txt') THEN CONVERT(binary(32), HASHBYTES('SHA2_256', [Content])) END",
            stored: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ContentFingerprint",
            schema: "security",
            table: "SignatureFiles");
    }
}
