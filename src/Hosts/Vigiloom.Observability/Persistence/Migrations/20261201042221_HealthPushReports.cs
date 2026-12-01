using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HealthPushReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_HealthObservations_Values",
                schema: "service",
                table: "HealthObservations");

            migrationBuilder.AddColumn<int>(
                name: "Mode",
                schema: "service",
                table: "HealthTargets",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AlterColumn<byte[]>(
                name: "NetworkVersion",
                schema: "service",
                table: "HealthObservations",
                type: "binary(8)",
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "binary(8)");

            migrationBuilder.AlterColumn<long>(
                name: "NetworkGeneration",
                schema: "service",
                table: "HealthObservations",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(long),
                oldType: "bigint");

            migrationBuilder.AddColumn<Guid>(
                name: "ReportId",
                schema: "service",
                table: "HealthObservations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_HealthObservations_TargetId_ReportId",
                schema: "service",
                table: "HealthObservations",
                columns: new[] { "TargetId", "ReportId" },
                unique: true,
                filter: "[ReportId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_HealthObservations_Values",
                schema: "service",
                table: "HealthObservations",
                sql: "[LeaseGeneration] > 0 AND ([NetworkGeneration] IS NULL OR [NetworkGeneration] > 0) AND [Kind] BETWEEN 1 AND 7");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_HealthObservations_TargetId_ReportId",
                schema: "service",
                table: "HealthObservations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_HealthObservations_Values",
                schema: "service",
                table: "HealthObservations");

            migrationBuilder.DropColumn(
                name: "Mode",
                schema: "service",
                table: "HealthTargets");

            migrationBuilder.DropColumn(
                name: "ReportId",
                schema: "service",
                table: "HealthObservations");

            migrationBuilder.AlterColumn<byte[]>(
                name: "NetworkVersion",
                schema: "service",
                table: "HealthObservations",
                type: "binary(8)",
                nullable: false,
                defaultValue: new byte[0],
                oldClrType: typeof(byte[]),
                oldType: "binary(8)",
                oldNullable: true);

            migrationBuilder.AlterColumn<long>(
                name: "NetworkGeneration",
                schema: "service",
                table: "HealthObservations",
                type: "bigint",
                nullable: false,
                defaultValue: 0L,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_HealthObservations_Values",
                schema: "service",
                table: "HealthObservations",
                sql: "[LeaseGeneration] > 0 AND [NetworkGeneration] > 0 AND [Kind] BETWEEN 1 AND 7");
        }
    }
}
