using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CompressTraceSpans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX ALL ON [service].[TraceSpans] REBUILD WITH (DATA_COMPRESSION = PAGE)");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX ALL ON [service].[TraceSpans] REBUILD WITH (DATA_COMPRESSION = NONE)");

        }
    }
}
