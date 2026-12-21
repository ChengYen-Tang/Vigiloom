using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261221142520_OtlpNetworkPolicy : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "OtlpNetworkPolicies",
            schema: "service",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                Name = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                AllowAll = table.Column<bool>(type: "bit", nullable: false),
                NetworksJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Version = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OtlpNetworkPolicies", x => x.Id)
                    .Annotation("SqlServer:Clustered", false);
                table.CheckConstraint("CK_OtlpNetworkPolicies_Central", "[Name] = 'central'");
            });

        migrationBuilder.CreateIndex(
            name: "IX_OtlpNetworkPolicies_Name",
            schema: "service",
            table: "OtlpNetworkPolicies",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OtlpNetworkPolicies_RowId",
            schema: "service",
            table: "OtlpNetworkPolicies",
            column: "RowId",
            unique: true)
            .Annotation("SqlServer:Clustered", true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "OtlpNetworkPolicies",
            schema: "service");
    }
}
