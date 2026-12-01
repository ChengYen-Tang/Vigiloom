using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.HostMonitoring.Persistence.HostMigrations
{
    /// <inheritdoc />
    public partial class CompressHostMetricRollups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX ALL ON [agent].[HostMetricRollups] REBUILD WITH (DATA_COMPRESSION = PAGE)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX ALL ON [agent].[HostMetricRollups] REBUILD WITH (DATA_COMPRESSION = NONE)");
        }
    }
}
