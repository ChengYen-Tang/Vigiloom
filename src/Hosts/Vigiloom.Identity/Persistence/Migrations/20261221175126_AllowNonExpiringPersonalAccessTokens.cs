using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Identity.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261221175126_AllowNonExpiringPersonalAccessTokens : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<DateTimeOffset>(
            name: "ExpiresAt",
            schema: "identity",
            table: "ApiCredentials",
            type: "datetimeoffset",
            nullable: true,
            oldClrType: typeof(DateTimeOffset),
            oldType: "datetimeoffset");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM [identity].[ApiCredentials] WHERE [ExpiresAt] IS NULL)
                THROW 51000, 'The previous schema requires an expiration date for every PAT.', 1;
            """);

        migrationBuilder.AlterColumn<DateTimeOffset>(
            name: "ExpiresAt",
            schema: "identity",
            table: "ApiCredentials",
            type: "datetimeoffset",
            nullable: false,
            oldClrType: typeof(DateTimeOffset),
            oldType: "datetimeoffset",
            oldNullable: true);
    }
}
