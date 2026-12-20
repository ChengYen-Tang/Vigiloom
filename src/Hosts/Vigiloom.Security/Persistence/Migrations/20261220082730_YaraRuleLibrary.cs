using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Security.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220082730_YaraRuleLibrary : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ChangedKeysJson",
            schema: "security",
            table: "YaraScans",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Directory",
            schema: "security",
            table: "YaraScans",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "RuleName",
            schema: "security",
            table: "YaraScans",
            type: "nvarchar(120)",
            maxLength: 120,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "YaraActor",
            schema: "security",
            table: "IntegrityScopes",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "YaraRuleId",
            schema: "security",
            table: "IntegrityScopes",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "YaraRules",
            schema: "security",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                Rules = table.Column<string>(type: "nvarchar(max)", maxLength: 65536, nullable: false),
                Source = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Version = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_YaraRules", x => x.Id)
                    .Annotation("SqlServer:Clustered", false);
            });

        migrationBuilder.CreateIndex(
            name: "IX_IntegrityScopes_YaraRuleId",
            schema: "security",
            table: "IntegrityScopes",
            column: "YaraRuleId");

        migrationBuilder.CreateIndex(
            name: "IX_YaraRules_Name",
            schema: "security",
            table: "YaraRules",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_YaraRules_RowId",
            schema: "security",
            table: "YaraRules",
            column: "RowId",
            unique: true)
            .Annotation("SqlServer:Clustered", true);

        migrationBuilder.AddForeignKey(
            name: "FK_IntegrityScopes_YaraRules_YaraRuleId",
            schema: "security",
            table: "IntegrityScopes",
            column: "YaraRuleId",
            principalSchema: "security",
            principalTable: "YaraRules",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_IntegrityScopes_YaraRules_YaraRuleId",
            schema: "security",
            table: "IntegrityScopes");

        migrationBuilder.DropTable(
            name: "YaraRules",
            schema: "security");

        migrationBuilder.DropIndex(
            name: "IX_IntegrityScopes_YaraRuleId",
            schema: "security",
            table: "IntegrityScopes");

        migrationBuilder.DropColumn(
            name: "ChangedKeysJson",
            schema: "security",
            table: "YaraScans");

        migrationBuilder.DropColumn(
            name: "Directory",
            schema: "security",
            table: "YaraScans");

        migrationBuilder.DropColumn(
            name: "RuleName",
            schema: "security",
            table: "YaraScans");

        migrationBuilder.DropColumn(
            name: "YaraActor",
            schema: "security",
            table: "IntegrityScopes");

        migrationBuilder.DropColumn(
            name: "YaraRuleId",
            schema: "security",
            table: "IntegrityScopes");
    }
}
