using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CompressTelemetryContexts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX ALL ON [service].[MetricContexts] REBUILD WITH (DATA_COMPRESSION = PAGE)");
            migrationBuilder.Sql("ALTER INDEX ALL ON [service].[TraceContexts] REBUILD WITH (DATA_COMPRESSION = PAGE)");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX ALL ON [service].[MetricContexts] REBUILD WITH (DATA_COMPRESSION = NONE)");
            migrationBuilder.Sql("ALTER INDEX ALL ON [service].[TraceContexts] REBUILD WITH (DATA_COMPRESSION = NONE)");

        }
    }
}
