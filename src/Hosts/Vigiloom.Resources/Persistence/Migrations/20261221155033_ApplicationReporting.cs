using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Resources.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261221155033_ApplicationReporting : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsSelf",
            schema: "resources",
            table: "ApplicationServices",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "IsSelf",
            schema: "resources",
            table: "ApplicationCandidates",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM resources.ApplicationServices) OR EXISTS (SELECT 1 FROM resources.ApplicationCandidates)
            BEGIN
                IF OBJECT_ID('tempdb..#ApplicationOrigins') IS NULL
                    THROW 51000, 'Run the Vigiloom migrator with the Observability connection to upgrade application identities.', 1;
                IF EXISTS (SELECT SourceId FROM resources.ApplicationServices EXCEPT SELECT Id FROM #ApplicationOrigins)
                    OR EXISTS (SELECT SourceId FROM resources.ApplicationCandidates EXCEPT SELECT Id FROM #ApplicationOrigins)
                    THROW 51000, 'Application source mapping is incomplete. Verify the Observability connection before retrying.', 1;
                UPDATE s SET IsSelf = src.IsSelf, RevokedAt = COALESCE(s.RevokedAt, src.RevokedAt)
                  FROM resources.ApplicationServices s JOIN #ApplicationOrigins src ON src.Id = s.SourceId;
                UPDATE c SET IsSelf = src.IsSelf
                  FROM resources.ApplicationCandidates c JOIN #ApplicationOrigins src ON src.Id = c.SourceId;
            END
            """);

        migrationBuilder.DropIndex(
            name: "IX_ApplicationServices_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationServices");

        migrationBuilder.DropIndex(
            name: "IX_ApplicationCandidates_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationCandidates");

        migrationBuilder.DropColumn(
            name: "SourceId",
            schema: "resources",
            table: "ApplicationServices");

        migrationBuilder.DropColumn(
            name: "SourceId",
            schema: "resources",
            table: "ApplicationCandidates");

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationServices_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationServices",
            columns: new[] { "IsSelf", "ServiceNamespaceBytes", "ServiceKey", "Environment" });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationCandidates_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationCandidates",
            columns: new[] { "IsSelf", "ServiceNamespaceBytes", "ServiceKey", "Environment" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM resources.ApplicationServices WHERE IsSelf = 1)
                OR EXISTS (SELECT 1 FROM resources.ApplicationCandidates WHERE IsSelf = 1)
                THROW 51000, 'Cannot reconstruct the internal telemetry identity.', 1;
            """);

        migrationBuilder.DropIndex(
            name: "IX_ApplicationServices_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationServices");

        migrationBuilder.DropIndex(
            name: "IX_ApplicationCandidates_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationCandidates");

        migrationBuilder.DropColumn(
            name: "IsSelf",
            schema: "resources",
            table: "ApplicationServices");

        migrationBuilder.DropColumn(
            name: "IsSelf",
            schema: "resources",
            table: "ApplicationCandidates");

        migrationBuilder.AddColumn<Guid>(
            name: "SourceId",
            schema: "resources",
            table: "ApplicationServices",
            type: "uniqueidentifier",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.AddColumn<Guid>(
            name: "SourceId",
            schema: "resources",
            table: "ApplicationCandidates",
            type: "uniqueidentifier",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.Sql("""
            UPDATE resources.ApplicationServices SET SourceId = Id;
            UPDATE c SET SourceId = COALESCE(s.Id, c.Id)
              FROM resources.ApplicationCandidates c LEFT JOIN resources.ApplicationServices s ON s.CandidateId = c.Id;
            """);

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationServices_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationServices",
            columns: new[] { "SourceId", "ServiceNamespaceBytes", "ServiceKey", "Environment" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationCandidates_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "resources",
            table: "ApplicationCandidates",
            columns: new[] { "SourceId", "ServiceNamespaceBytes", "ServiceKey", "Environment" },
            unique: true);
    }
}
