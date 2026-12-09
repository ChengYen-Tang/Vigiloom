using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations;

/// <inheritdoc />
public partial class _20261208164019_AgentFeatureControls : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "DisabledFeatures",
            schema: "agent",
            table: "Settings",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "EnabledFeatures",
            schema: "agent",
            table: "Settings",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "DisabledFeatures",
            schema: "agent",
            table: "SettingAudits",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "EffectiveFeatures",
            schema: "agent",
            table: "SettingAudits",
            type: "int",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "EnabledFeatures",
            schema: "agent",
            table: "SettingAudits",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "AppliedFeatures",
            schema: "agent",
            table: "HostAgentStatuses",
            type: "int",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "DisabledFeatures",
            schema: "agent",
            table: "Settings");

        migrationBuilder.DropColumn(
            name: "EnabledFeatures",
            schema: "agent",
            table: "Settings");

        migrationBuilder.DropColumn(
            name: "DisabledFeatures",
            schema: "agent",
            table: "SettingAudits");

        migrationBuilder.DropColumn(
            name: "EffectiveFeatures",
            schema: "agent",
            table: "SettingAudits");

        migrationBuilder.DropColumn(
            name: "EnabledFeatures",
            schema: "agent",
            table: "SettingAudits");

        migrationBuilder.DropColumn(
            name: "AppliedFeatures",
            schema: "agent",
            table: "HostAgentStatuses");
    }
}
