using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261221170036_RemoveLogAdmission : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TABLE IF EXISTS [logquota].[TraceBuckets], [logquota].[TracePolicies],
                [logquota].[Buckets], [logquota].[Policies], [logquota].[__EFMigrationsHistory];
            IF SCHEMA_ID(N'logquota') IS NOT NULL AND NOT EXISTS
                (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'logquota'))
                EXEC(N'DROP SCHEMA [logquota]');
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The previous release recreates its separate admission schema on startup.
    }
}
