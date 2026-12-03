using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StabilityEvidenceCorrections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FirstHttpMinute",
                schema: "service",
                table: "StabilityServiceStates",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InstanceCausesJson",
                schema: "service",
                table: "StabilityServiceStates",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FirstHttpMinute",
                schema: "service",
                table: "StabilityServiceStates");

            migrationBuilder.DropColumn(
                name: "InstanceCausesJson",
                schema: "service",
                table: "StabilityServiceStates");
        }
    }
}
