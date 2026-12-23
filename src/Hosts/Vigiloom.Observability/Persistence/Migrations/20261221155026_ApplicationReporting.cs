using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261221155026_ApplicationReporting : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsSelf",
            schema: "service",
            table: "Services",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<Guid>(
            name: "ReportKeyId",
            schema: "service",
            table: "Services",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<byte[]>(
            name: "ReportVerifier",
            schema: "service",
            table: "Services",
            type: "binary(32)",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "IsSelf",
            schema: "service",
            table: "Candidates",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            UPDATE c SET IsSelf = src.IsSelf
              FROM service.Candidates c JOIN service.Sources src ON src.Id = c.SourceId;

            -- Preserve current evidence only when both old row versions still matched.
            SELECT h.TargetId INTO #current
              FROM service.HealthSchedules h JOIN service.HealthTargets t ON t.Id = h.TargetId
              JOIN service.Services s ON s.Id = t.ServiceId JOIN service.Sources src ON src.Id = s.SourceId
              WHERE h.ServiceVersion = s.Version AND h.SourceVersion = src.Version AND src.RevokedAt IS NULL;

            UPDATE s SET IsSelf = src.IsSelf, RevokedAt = COALESCE(s.RevokedAt, src.RevokedAt),
                         ReportKeyId = CASE WHEN src.IsSelf = 0 AND src.RevokedAt IS NULL AND src.Verifier <> 0x THEN src.Id END,
                         ReportVerifier = CASE WHEN src.IsSelf = 0 AND src.RevokedAt IS NULL AND src.Verifier <> 0x THEN src.Verifier END
              FROM service.Services s JOIN service.Sources src ON src.Id = s.SourceId;

            UPDATE h SET ServiceVersion = s.Version
              FROM service.HealthSchedules h JOIN #current c ON c.TargetId = h.TargetId
              JOIN service.HealthTargets t ON t.Id = h.TargetId JOIN service.Services s ON s.Id = t.ServiceId;
            DROP TABLE #current;
            """);

        migrationBuilder.DropForeignKey(
            name: "FK_Candidates_Sources_SourceId",
            schema: "service",
            table: "Candidates");

        migrationBuilder.DropForeignKey(
            name: "FK_Instances_Services_ServiceId_SourceScopeId",
            schema: "service",
            table: "Instances");

        migrationBuilder.DropForeignKey(
            name: "FK_ReceptionRejections_Sources_ExampleSourceId",
            schema: "service",
            table: "ReceptionRejections");

        migrationBuilder.DropForeignKey(
            name: "FK_Services_Sources_SourceId",
            schema: "service",
            table: "Services");

        migrationBuilder.DropTable(
            name: "CollectorRoutes",
            schema: "service");

        migrationBuilder.DropTable(
            name: "Collectors",
            schema: "service");

        migrationBuilder.DropTable(
            name: "Sources",
            schema: "service");

        migrationBuilder.DropUniqueConstraint(
            name: "AK_Services_Id_SourceId",
            schema: "service",
            table: "Services");

        migrationBuilder.DropIndex(
            name: "IX_Services_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Services");

        migrationBuilder.DropIndex(
            name: "IX_ReceptionRejections_ExampleSourceId",
            schema: "service",
            table: "ReceptionRejections");

        migrationBuilder.DropIndex(
            name: "IX_Instances_ServiceId_SourceScopeId_ExternalInstanceIdBytes",
            schema: "service",
            table: "Instances");

        migrationBuilder.DropIndex(
            name: "IX_Instances_ServiceId_SourceScopeId_ExternalInstanceIdBytes_RetiredAt",
            schema: "service",
            table: "Instances");

        migrationBuilder.DropIndex(
            name: "IX_Candidates_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Candidates");

        migrationBuilder.DropColumn(
            name: "ExampleSourceId",
            schema: "service",
            table: "ReceptionRejections");

        migrationBuilder.DropColumn(
            name: "SourceScopeId",
            schema: "service",
            table: "Instances");

        migrationBuilder.DropColumn(
            name: "SourceVersion",
            schema: "service",
            table: "HealthSchedules");

        migrationBuilder.DropColumn(
            name: "SourceVersion",
            schema: "service",
            table: "HealthObservations");

        migrationBuilder.DropColumn(
            name: "SourceId",
            schema: "service",
            table: "Candidates");

        migrationBuilder.RenameColumn(
            name: "SourceId",
            schema: "service",
            table: "Services",
            newName: "MetricSeriesScope");

        migrationBuilder.CreateIndex(
            name: "IX_Services_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Services",
            columns: new[] { "IsSelf", "ServiceNamespaceBytes", "ServiceKey", "Environment" });

        migrationBuilder.CreateIndex(
            name: "IX_Services_ReportKeyId",
            schema: "service",
            table: "Services",
            column: "ReportKeyId",
            filter: "[ReportKeyId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Instances_ServiceId_ExternalInstanceIdBytes",
            schema: "service",
            table: "Instances",
            columns: new[] { "ServiceId", "ExternalInstanceIdBytes" },
            unique: true,
            filter: "[RetiredAt] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Instances_ServiceId_ExternalInstanceIdBytes_RetiredAt",
            schema: "service",
            table: "Instances",
            columns: new[] { "ServiceId", "ExternalInstanceIdBytes", "RetiredAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Candidates_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Candidates",
            columns: new[] { "IsSelf", "ServiceNamespaceBytes", "ServiceKey", "Environment" });

        migrationBuilder.AddForeignKey(
            name: "FK_Instances_Services_ServiceId",
            schema: "service",
            table: "Instances",
            column: "ServiceId",
            principalSchema: "service",
            principalTable: "Services",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // A legacy schema cannot represent independent keys or safely infer a shared Self identity.
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM service.Services WHERE IsSelf = 1 OR ReportKeyId IS NOT NULL OR MetricSeriesScope <> Id)
                OR EXISTS (SELECT 1 FROM service.Candidates WHERE IsSelf = 1)
                THROW 51000, 'Cannot downgrade applications with internal identities, migrated history or active reporting keys.', 1;
            """);

        migrationBuilder.DropForeignKey(
            name: "FK_Instances_Services_ServiceId",
            schema: "service",
            table: "Instances");

        migrationBuilder.DropIndex(
            name: "IX_Services_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Services");

        migrationBuilder.DropIndex(
            name: "IX_Services_ReportKeyId",
            schema: "service",
            table: "Services");

        migrationBuilder.DropIndex(
            name: "IX_Instances_ServiceId_ExternalInstanceIdBytes",
            schema: "service",
            table: "Instances");

        migrationBuilder.DropIndex(
            name: "IX_Instances_ServiceId_ExternalInstanceIdBytes_RetiredAt",
            schema: "service",
            table: "Instances");

        migrationBuilder.DropIndex(
            name: "IX_Candidates_IsSelf_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Candidates");

        migrationBuilder.DropColumn(
            name: "IsSelf",
            schema: "service",
            table: "Services");

        migrationBuilder.DropColumn(
            name: "ReportKeyId",
            schema: "service",
            table: "Services");

        migrationBuilder.DropColumn(
            name: "ReportVerifier",
            schema: "service",
            table: "Services");

        migrationBuilder.DropColumn(
            name: "IsSelf",
            schema: "service",
            table: "Candidates");

        migrationBuilder.RenameColumn(
            name: "MetricSeriesScope",
            schema: "service",
            table: "Services",
            newName: "SourceId");

        migrationBuilder.AddColumn<Guid>(
            name: "ExampleSourceId",
            schema: "service",
            table: "ReceptionRejections",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "SourceScopeId",
            schema: "service",
            table: "Instances",
            type: "uniqueidentifier",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.AddColumn<byte[]>(
            name: "SourceVersion",
            schema: "service",
            table: "HealthSchedules",
            type: "binary(8)",
            nullable: true);

        migrationBuilder.AddColumn<byte[]>(
            name: "SourceVersion",
            schema: "service",
            table: "HealthObservations",
            type: "binary(8)",
            nullable: false,
            defaultValue: new byte[0]);

        migrationBuilder.AddColumn<Guid>(
            name: "SourceId",
            schema: "service",
            table: "Candidates",
            type: "uniqueidentifier",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.AddUniqueConstraint(
            name: "AK_Services_Id_SourceId",
            schema: "service",
            table: "Services",
            columns: new[] { "Id", "SourceId" });

        migrationBuilder.CreateTable(
            name: "Collectors",
            schema: "service",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                MonitoringServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Name = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Version = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Collectors", x => x.Id)
                    .Annotation("SqlServer:Clustered", false);
                table.ForeignKey(
                    name: "FK_Collectors_Services_MonitoringServiceId",
                    column: x => x.MonitoringServiceId,
                    principalSchema: "service",
                    principalTable: "Services",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Sources",
            schema: "service",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                IsSelf = table.Column<bool>(type: "bit", nullable: false),
                Name = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                RevokedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Verifier = table.Column<byte[]>(type: "binary(32)", nullable: false),
                Version = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Sources", x => x.Id)
                    .Annotation("SqlServer:Clustered", false);
            });

        migrationBuilder.CreateTable(
            name: "CollectorRoutes",
            schema: "service",
            columns: table => new
            {
                CollectorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                SourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Exporter = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                ExporterBytes = table.Column<byte[]>(type: "varbinary(256)", nullable: false, computedColumnSql: "CONVERT(varbinary(256), [Exporter])", stored: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CollectorRoutes", x => new { x.CollectorId, x.SourceId })
                    .Annotation("SqlServer:Clustered", true);
                table.ForeignKey(
                    name: "FK_CollectorRoutes_Collectors_CollectorId",
                    column: x => x.CollectorId,
                    principalSchema: "service",
                    principalTable: "Collectors",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_CollectorRoutes_Sources_SourceId",
                    column: x => x.SourceId,
                    principalSchema: "service",
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.Sql("""
            UPDATE c SET SourceId = COALESCE(s.Id, c.Id)
              FROM service.Candidates c LEFT JOIN service.Services s ON s.CandidateId = c.Id;
            INSERT service.Sources (Id, Name, CreatedAt, UpdatedAt, Verifier, IsSelf)
              SELECT Id, DisplayName, CreatedAt, UpdatedAt, 0x, 0 FROM service.Services
              UNION ALL SELECT c.Id, c.DisplayName, SYSUTCDATETIME(), SYSUTCDATETIME(), 0x, 0
              FROM service.Candidates c WHERE c.SourceId = c.Id;
            UPDATE service.Instances SET SourceScopeId = ServiceId;
            UPDATE h SET SourceVersion = src.Version FROM service.HealthSchedules h
              JOIN service.HealthTargets t ON t.Id = h.TargetId JOIN service.Sources src ON src.Id = t.ServiceId
              WHERE h.ServiceVersion IS NOT NULL;
            """);

        migrationBuilder.CreateIndex(
            name: "IX_Services_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Services",
            columns: new[] { "SourceId", "ServiceNamespaceBytes", "ServiceKey", "Environment" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ReceptionRejections_ExampleSourceId",
            schema: "service",
            table: "ReceptionRejections",
            column: "ExampleSourceId");

        migrationBuilder.CreateIndex(
            name: "IX_Instances_ServiceId_SourceScopeId_ExternalInstanceIdBytes",
            schema: "service",
            table: "Instances",
            columns: new[] { "ServiceId", "SourceScopeId", "ExternalInstanceIdBytes" },
            unique: true,
            filter: "[RetiredAt] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Instances_ServiceId_SourceScopeId_ExternalInstanceIdBytes_RetiredAt",
            schema: "service",
            table: "Instances",
            columns: new[] { "ServiceId", "SourceScopeId", "ExternalInstanceIdBytes", "RetiredAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Candidates_SourceId_ServiceNamespaceBytes_ServiceKey_Environment",
            schema: "service",
            table: "Candidates",
            columns: new[] { "SourceId", "ServiceNamespaceBytes", "ServiceKey", "Environment" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CollectorRoutes_CollectorId_ExporterBytes",
            schema: "service",
            table: "CollectorRoutes",
            columns: new[] { "CollectorId", "ExporterBytes" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CollectorRoutes_SourceId",
            schema: "service",
            table: "CollectorRoutes",
            column: "SourceId");

        migrationBuilder.CreateIndex(
            name: "IX_Collectors_MonitoringServiceId",
            schema: "service",
            table: "Collectors",
            column: "MonitoringServiceId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Collectors_RowId",
            schema: "service",
            table: "Collectors",
            column: "RowId",
            unique: true)
            .Annotation("SqlServer:Clustered", true);

        migrationBuilder.CreateIndex(
            name: "IX_Sources_IsSelf",
            schema: "service",
            table: "Sources",
            column: "IsSelf",
            unique: true,
            filter: "[IsSelf] = 1");

        migrationBuilder.CreateIndex(
            name: "IX_Sources_RowId",
            schema: "service",
            table: "Sources",
            column: "RowId",
            unique: true)
            .Annotation("SqlServer:Clustered", true);

        migrationBuilder.AddForeignKey(
            name: "FK_Candidates_Sources_SourceId",
            schema: "service",
            table: "Candidates",
            column: "SourceId",
            principalSchema: "service",
            principalTable: "Sources",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_Instances_Services_ServiceId_SourceScopeId",
            schema: "service",
            table: "Instances",
            columns: new[] { "ServiceId", "SourceScopeId" },
            principalSchema: "service",
            principalTable: "Services",
            principalColumns: new[] { "Id", "SourceId" },
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_ReceptionRejections_Sources_ExampleSourceId",
            schema: "service",
            table: "ReceptionRejections",
            column: "ExampleSourceId",
            principalSchema: "service",
            principalTable: "Sources",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);

        migrationBuilder.AddForeignKey(
            name: "FK_Services_Sources_SourceId",
            schema: "service",
            table: "Services",
            column: "SourceId",
            principalSchema: "service",
            principalTable: "Sources",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }
}
