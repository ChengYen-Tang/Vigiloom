using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Identity.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261221121339_PersonalAccessTokens : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "McpActorId",
            schema: "identity",
            table: "ApiCredentials",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Uses",
            schema: "identity",
            table: "ApiCredentials",
            type: "int",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.CreateIndex(
            name: "IX_ApiCredentials_CreatedBy_CreatedAt",
            schema: "identity",
            table: "ApiCredentials",
            columns: new[] { "CreatedBy", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_ApiCredentials_McpActorId",
            schema: "identity",
            table: "ApiCredentials",
            column: "McpActorId",
            unique: true,
            filter: "[McpActorId] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM [identity].[ApiCredentials] WHERE [Uses] <> 1 OR [McpActorId] IS NOT NULL)
                THROW 50001, 'Cannot remove PAT permissions and MCP audit identities while they are in use.', 1;
            """);
        migrationBuilder.DropIndex(
            name: "IX_ApiCredentials_CreatedBy_CreatedAt",
            schema: "identity",
            table: "ApiCredentials");

        migrationBuilder.DropIndex(
            name: "IX_ApiCredentials_McpActorId",
            schema: "identity",
            table: "ApiCredentials");

        migrationBuilder.DropColumn(
            name: "McpActorId",
            schema: "identity",
            table: "ApiCredentials");

        migrationBuilder.DropColumn(
            name: "Uses",
            schema: "identity",
            table: "ApiCredentials");
    }
}
