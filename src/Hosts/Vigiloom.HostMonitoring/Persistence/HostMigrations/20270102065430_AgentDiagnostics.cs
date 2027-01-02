using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20270102065430_AgentDiagnostics : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DiagnosticIncidents",
            schema: "agent",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                AgentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                FirstAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LastAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Condition = table.Column<int>(type: "int", nullable: false),
                Fingerprint = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                Manual = table.Column<bool>(type: "bit", nullable: false),
                Occurrences = table.Column<int>(type: "int", nullable: false),
                StoredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                PackageBytes = table.Column<int>(type: "int", nullable: false),
                SummaryOnly = table.Column<bool>(type: "bit", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DiagnosticIncidents", x => x.Id)
                    .Annotation("SqlServer:Clustered", false);
            });

        migrationBuilder.CreateTable(
            name: "Watchdogs",
            schema: "agent",
            columns: table => new
            {
                AgentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                RowId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                ReceivedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ObservedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Version = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false),
                SampleJson = table.Column<string>(type: "varchar(4096)", unicode: false, maxLength: 4096, nullable: false),
                CommandId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                Restart = table.Column<bool>(type: "bit", nullable: false),
                Succeeded = table.Column<bool>(type: "bit", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Watchdogs", x => x.AgentId)
                    .Annotation("SqlServer:Clustered", false);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DiagnosticIncidents_DeviceId_FirstAt",
            schema: "agent",
            table: "DiagnosticIncidents",
            columns: new[] { "DeviceId", "FirstAt" });

        migrationBuilder.CreateIndex(
            name: "IX_DiagnosticIncidents_FirstAt",
            schema: "agent",
            table: "DiagnosticIncidents",
            column: "FirstAt");

        migrationBuilder.CreateIndex(
            name: "IX_DiagnosticIncidents_RowId",
            schema: "agent",
            table: "DiagnosticIncidents",
            column: "RowId",
            unique: true)
            .Annotation("SqlServer:Clustered", true);

        migrationBuilder.CreateIndex(
            name: "IX_DiagnosticIncidents_StoredAt",
            schema: "agent",
            table: "DiagnosticIncidents",
            column: "StoredAt",
            filter: "[StoredAt] IS NOT NULL")
            .Annotation("SqlServer:Include", new[] { "Fingerprint", "DeviceId", "PackageBytes", "Manual" });

        migrationBuilder.CreateIndex(
            name: "IX_Watchdogs_DeviceId",
            schema: "agent",
            table: "Watchdogs",
            column: "DeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_Watchdogs_RowId",
            schema: "agent",
            table: "Watchdogs",
            column: "RowId",
            unique: true)
            .Annotation("SqlServer:Clustered", true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM agent.DiagnosticIncidents WITH (TABLOCKX, HOLDLOCK))
                OR EXISTS (SELECT 1 FROM agent.Watchdogs WITH (TABLOCKX, HOLDLOCK))
                THROW 51001, 'Cannot remove live diagnostic history or watchdog state.', 1;
            """);

        migrationBuilder.DropTable(
            name: "DiagnosticIncidents",
            schema: "agent");

        migrationBuilder.DropTable(
            name: "Watchdogs",
            schema: "agent");
    }
}
