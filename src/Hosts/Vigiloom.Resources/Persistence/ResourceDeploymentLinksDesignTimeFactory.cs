using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Resources.Persistence;

public sealed class ResourceDeploymentLinksDesignTimeFactory : IDesignTimeDbContextFactory<ResourceDeploymentLinksDbContext>
{
    public ResourceDeploymentLinksDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<ResourceDeploymentLinksDbContext>()
        .UseSqlServer(Environment.GetEnvironmentVariable("VIGILOOM_DESIGN_SQL_CONNECTION") ?? "Server=(localdb)\\MSSQLLocalDB;Database=VigiloomDev;Trusted_Connection=True;TrustServerCertificate=True",
            sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable(ResourceDeploymentLinksDbContext.MigrationHistory, "resources"))
        .Options);
}
