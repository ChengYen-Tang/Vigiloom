using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations
{
    /// <inheritdoc />
    public partial class PreserveDeviceAuditsOnDeletion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_HostLogSourceAudits_HostLogSources_SourceId",
                schema: "agent",
                table: "HostLogSourceAudits");

            migrationBuilder.DropForeignKey(
                name: "FK_HostMetricThresholdAudits_HostMetricThresholds_ThresholdId",
                schema: "agent",
                table: "HostMetricThresholdAudits");

            migrationBuilder.DropForeignKey(
                name: "FK_MetricSettingAudits_MetricSettings_SettingId",
                schema: "agent",
                table: "MetricSettingAudits");

            migrationBuilder.DropForeignKey(
                name: "FK_QueueCapacityAudits_QueueCapacitySettings_SettingId",
                schema: "agent",
                table: "QueueCapacityAudits");

            migrationBuilder.DropForeignKey(
                name: "FK_SettingAudits_Settings_SettingId",
                schema: "agent",
                table: "SettingAudits");

            migrationBuilder.DropIndex(
                name: "IX_SettingAudits_SettingId",
                schema: "agent",
                table: "SettingAudits");

            migrationBuilder.DropIndex(
                name: "IX_QueueCapacityAudits_SettingId",
                schema: "agent",
                table: "QueueCapacityAudits");

            migrationBuilder.DropIndex(
                name: "IX_MetricSettingAudits_SettingId",
                schema: "agent",
                table: "MetricSettingAudits");

            migrationBuilder.DropIndex(
                name: "IX_HostMetricThresholdAudits_ThresholdId",
                schema: "agent",
                table: "HostMetricThresholdAudits");

            migrationBuilder.DropIndex(
                name: "IX_HostLogSourceAudits_SourceId",
                schema: "agent",
                table: "HostLogSourceAudits");

            migrationBuilder.AddColumn<Guid>(
                name: "AgentId",
                schema: "agent",
                table: "HostMetricThresholdAudits",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Dimension",
                schema: "agent",
                table: "HostMetricThresholdAudits",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Kind",
                schema: "agent",
                table: "HostMetricThresholdAudits",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Source",
                schema: "agent",
                table: "HostMetricThresholdAudits",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DeletedHostDevices",
                schema: "agent",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeletedHostDevices", x => x.DeviceId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM agent.DeletedHostDevices WITH (TABLOCKX, HOLDLOCK))
                    THROW 51000, 'Cannot remove host deletion protection or restore audit foreign keys after a device has been deleted.', 1;
                """);

            migrationBuilder.DropTable(
                name: "DeletedHostDevices",
                schema: "agent");

            migrationBuilder.DropColumn(
                name: "AgentId",
                schema: "agent",
                table: "HostMetricThresholdAudits");

            migrationBuilder.DropColumn(
                name: "Dimension",
                schema: "agent",
                table: "HostMetricThresholdAudits");

            migrationBuilder.DropColumn(
                name: "Kind",
                schema: "agent",
                table: "HostMetricThresholdAudits");

            migrationBuilder.DropColumn(
                name: "Source",
                schema: "agent",
                table: "HostMetricThresholdAudits");

            migrationBuilder.CreateIndex(
                name: "IX_SettingAudits_SettingId",
                schema: "agent",
                table: "SettingAudits",
                column: "SettingId");

            migrationBuilder.CreateIndex(
                name: "IX_QueueCapacityAudits_SettingId",
                schema: "agent",
                table: "QueueCapacityAudits",
                column: "SettingId");

            migrationBuilder.CreateIndex(
                name: "IX_MetricSettingAudits_SettingId",
                schema: "agent",
                table: "MetricSettingAudits",
                column: "SettingId");

            migrationBuilder.CreateIndex(
                name: "IX_HostMetricThresholdAudits_ThresholdId",
                schema: "agent",
                table: "HostMetricThresholdAudits",
                column: "ThresholdId");

            migrationBuilder.CreateIndex(
                name: "IX_HostLogSourceAudits_SourceId",
                schema: "agent",
                table: "HostLogSourceAudits",
                column: "SourceId");

            migrationBuilder.AddForeignKey(
                name: "FK_HostLogSourceAudits_HostLogSources_SourceId",
                schema: "agent",
                table: "HostLogSourceAudits",
                column: "SourceId",
                principalSchema: "agent",
                principalTable: "HostLogSources",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_HostMetricThresholdAudits_HostMetricThresholds_ThresholdId",
                schema: "agent",
                table: "HostMetricThresholdAudits",
                column: "ThresholdId",
                principalSchema: "agent",
                principalTable: "HostMetricThresholds",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_MetricSettingAudits_MetricSettings_SettingId",
                schema: "agent",
                table: "MetricSettingAudits",
                column: "SettingId",
                principalSchema: "agent",
                principalTable: "MetricSettings",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_QueueCapacityAudits_QueueCapacitySettings_SettingId",
                schema: "agent",
                table: "QueueCapacityAudits",
                column: "SettingId",
                principalSchema: "agent",
                principalTable: "QueueCapacitySettings",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_SettingAudits_Settings_SettingId",
                schema: "agent",
                table: "SettingAudits",
                column: "SettingId",
                principalSchema: "agent",
                principalTable: "Settings",
                principalColumn: "Id");
        }
    }
}
