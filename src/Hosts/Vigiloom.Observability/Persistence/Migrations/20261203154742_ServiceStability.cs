using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ServiceStability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "StabilitySettingsJson",
                schema: "service",
                table: "TelemetryRetentionSettings",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "IncidentEvidence",
                schema: "service",
                columns: table => new
                {
                    RowId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InstanceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Minute = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Signal = table.Column<byte>(type: "tinyint", nullable: false),
                    Payload = table.Column<byte[]>(type: "varbinary(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IncidentEvidence", x => x.RowId)
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_IncidentEvidence_Services_ServiceId",
                        column: x => x.ServiceId,
                        principalSchema: "service",
                        principalTable: "Services",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StabilityMetricCursors",
                schema: "service",
                columns: table => new
                {
                    RowId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InstanceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SeriesHash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    LastAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Point = table.Column<byte[]>(type: "varbinary(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StabilityMetricCursors", x => x.RowId)
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_StabilityMetricCursors_Services_ServiceId",
                        column: x => x.ServiceId,
                        principalSchema: "service",
                        principalTable: "Services",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StabilityMetrics",
                schema: "service",
                columns: table => new
                {
                    RowId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    InstanceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Start = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Daily = table.Column<bool>(type: "bit", nullable: false),
                    HasHttpData = table.Column<bool>(type: "bit", nullable: false),
                    Requests = table.Column<long>(type: "bigint", nullable: false),
                    Errors = table.Column<long>(type: "bigint", nullable: false),
                    RequestsWithStatus = table.Column<long>(type: "bigint", nullable: false),
                    Seconds = table.Column<double>(type: "float", nullable: false),
                    Incomplete = table.Column<bool>(type: "bit", nullable: false),
                    Abnormal = table.Column<bool>(type: "bit", nullable: false),
                    PeakCpu = table.Column<double>(type: "float", nullable: true),
                    PeakMemory = table.Column<double>(type: "float", nullable: true),
                    Distribution = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StabilityMetrics", x => x.RowId)
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_StabilityMetrics_Services_ServiceId",
                        column: x => x.ServiceId,
                        principalSchema: "service",
                        principalTable: "Services",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StabilityServiceStates",
                schema: "service",
                columns: table => new
                {
                    ServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EvaluatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Causes = table.Column<byte>(type: "tinyint", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StabilityServiceStates", x => x.ServiceId)
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_StabilityServiceStates_Services_ServiceId",
                        column: x => x.ServiceId,
                        principalSchema: "service",
                        principalTable: "Services",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IncidentEvidence_InstanceId_ServiceId",
                schema: "service",
                table: "IncidentEvidence",
                columns: new[] { "InstanceId", "ServiceId" });

            migrationBuilder.CreateIndex(
                name: "IX_IncidentEvidence_Minute",
                schema: "service",
                table: "IncidentEvidence",
                column: "Minute");

            migrationBuilder.CreateIndex(
                name: "IX_IncidentEvidence_ServiceId_Minute_Signal",
                schema: "service",
                table: "IncidentEvidence",
                columns: new[] { "ServiceId", "Minute", "Signal" });

            migrationBuilder.CreateIndex(
                name: "IX_StabilityMetricCursors_LastAt",
                schema: "service",
                table: "StabilityMetricCursors",
                column: "LastAt");

            migrationBuilder.CreateIndex(
                name: "IX_StabilityMetricCursors_ServiceId_SeriesHash",
                schema: "service",
                table: "StabilityMetricCursors",
                columns: new[] { "ServiceId", "SeriesHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StabilityMetrics_ServiceId_Start_Daily_InstanceId",
                schema: "service",
                table: "StabilityMetrics",
                columns: new[] { "ServiceId", "Start", "Daily", "InstanceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StabilityMetrics_Start",
                schema: "service",
                table: "StabilityMetrics",
                column: "Start");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IncidentEvidence",
                schema: "service");

            migrationBuilder.DropTable(
                name: "StabilityMetricCursors",
                schema: "service");

            migrationBuilder.DropTable(
                name: "StabilityMetrics",
                schema: "service");

            migrationBuilder.DropTable(
                name: "StabilityServiceStates",
                schema: "service");

            migrationBuilder.DropColumn(
                name: "StabilitySettingsJson",
                schema: "service",
                table: "TelemetryRetentionSettings");
        }
    }
}
