using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AccommodateLargerYaraFiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_SignatureFiles_Content",
                schema: "security",
                table: "SignatureFiles");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SignatureFiles_Content",
                schema: "security",
                table: "SignatureFiles",
                sql: "DATALENGTH([Content]) BETWEEN 1 AND CASE WHEN [Kind] = 1 THEN 2097152 ELSE 1048576 END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_SignatureFiles_Content",
                schema: "security",
                table: "SignatureFiles");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SignatureFiles_Content",
                schema: "security",
                table: "SignatureFiles",
                sql: "DATALENGTH([Content]) BETWEEN 1 AND 1048576");
        }
    }
}
