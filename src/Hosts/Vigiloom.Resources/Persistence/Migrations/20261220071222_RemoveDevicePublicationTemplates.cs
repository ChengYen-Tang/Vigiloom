using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Resources.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220071222_RemoveDevicePublicationTemplates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Retired or missing templates never made their devices visible. Do not publish them on upgrade.
        migrationBuilder.Sql("""
            UPDATE d
            SET IsPublic = CASE WHEN d.IsPublic = 1 AND t.Id IS NOT NULL THEN 1 ELSE 0 END,
                PublicPolicyVersion = CASE WHEN d.IsPublic = 1 AND t.Id IS NOT NULL THEN N'baseline-v1' END,
                PublicSince = CASE WHEN d.IsPublic = 1 AND t.Id IS NOT NULL
                                   THEN d.PublicSince END
            FROM resources.Devices d
            LEFT JOIN resources.PublicTemplates t ON t.Id = d.PublicTemplateId AND t.IsRetired = 0
                AND (d.PublicPolicyVersion + N'!') COLLATE Latin1_General_100_BIN2 = N'template-v1!'
            WHERE d.PublicTemplateId IS NOT NULL OR d.PublicPolicyVersion = N'template-v1';
            """);

        migrationBuilder.DropTable(
            name: "PublicTemplates",
            schema: "resources");

        migrationBuilder.DropIndex(
            name: "IX_Devices_PublicTemplateId",
            schema: "resources",
            table: "Devices");

        migrationBuilder.DropColumn(
            name: "PublicTemplateId",
            schema: "resources",
            table: "Devices");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "PublicTemplateId",
            schema: "resources",
            table: "Devices",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "PublicTemplates",
            schema: "resources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                HistoryDays = table.Column<int>(type: "int", nullable: false),
                HistorySince = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                IsDefault = table.Column<bool>(type: "bit", nullable: false),
                IsRetired = table.Column<bool>(type: "bit", nullable: false),
                Name = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false, collation: "Latin1_General_100_CI_AS_SC"),
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                ShowLatency = table.Column<bool>(type: "bit", nullable: false),
                ShowObservedAt = table.Column<bool>(type: "bit", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Version = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PublicTemplates", x => x.Id)
                    .Annotation("SqlServer:Clustered", false);
                table.CheckConstraint("CK_PublicTemplates_DefaultActive", "[IsDefault] = 0 OR [IsRetired] = 0");
                table.CheckConstraint("CK_PublicTemplates_HistoryPeriod", "([HistoryDays] = 0 AND [HistorySince] IS NULL) OR ([HistoryDays] BETWEEN 1 AND 7 AND [HistorySince] IS NOT NULL)");
            });

        migrationBuilder.CreateIndex(
            name: "IX_Devices_PublicTemplateId",
            schema: "resources",
            table: "Devices",
            column: "PublicTemplateId",
            filter: "[PublicTemplateId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_PublicTemplates_IsDefault",
            schema: "resources",
            table: "PublicTemplates",
            column: "IsDefault",
            unique: true,
            filter: "[IsDefault] = 1");

        migrationBuilder.CreateIndex(
            name: "IX_PublicTemplates_Name",
            schema: "resources",
            table: "PublicTemplates",
            column: "Name",
            unique: true,
            filter: "[IsRetired] = 0");

        migrationBuilder.CreateIndex(
            name: "IX_PublicTemplates_RowId",
            schema: "resources",
            table: "PublicTemplates",
            column: "RowId",
            unique: true)
            .Annotation("SqlServer:Clustered", true);
    }
}
