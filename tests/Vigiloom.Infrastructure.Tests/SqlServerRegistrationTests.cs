using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Testing.SqlServer;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
public sealed class SqlServerRegistrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task DatabaseReadiness_ReportsAccessibleDatabase() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<FactoryTestContext>(database.ConnectionString);
            using ServiceProvider provider = services.BuildServiceProvider();
            DatabaseReadiness<FactoryTestContext> check = new(provider.GetRequiredService<IDbContextFactory<FactoryTestContext>>());
            HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext(), token);
            Assert.AreEqual(HealthStatus.Healthy, result.Status);
        }, TestContext.CancellationToken);

    [TestMethod]
    public async Task PooledFactory_ConcurrentLeasesKeepTrackingIndependent()
    {
        ServiceCollection services = new();
        services.AddModuleSqlServer<FactoryTestContext>("Server=localhost;Database=VigiloomTests;Integrated Security=true;TrustServerCertificate=true", pooled: true);
        using ServiceProvider provider = services.BuildServiceProvider();
        IDbContextFactory<FactoryTestContext> factory = provider.GetRequiredService<IDbContextFactory<FactoryTestContext>>();
        using FactoryTestContext first = factory.CreateDbContext();
        using FactoryTestContext second = factory.CreateDbContext();
        Assert.AreNotSame(first, second);
        await Task.WhenAll(
            Task.Run(() => first.Add(new FactoryTestEntity { Id = 1 }), TestContext.CancellationToken),
            Task.Run(() => second.Add(new FactoryTestEntity { Id = 2 }), TestContext.CancellationToken));
        Assert.HasCount(1, first.ChangeTracker.Entries());
        Assert.HasCount(1, second.ChangeTracker.Entries());
        Assert.AreEqual(1, first.ChangeTracker.Entries<FactoryTestEntity>().Single().Entity.Id);
        Assert.AreEqual(2, second.ChangeTracker.Entries<FactoryTestEntity>().Single().Entity.Id);
        Assert.AreNotSame(first.Database.GetDbConnection(), second.Database.GetDbConnection());
    }

    [TestMethod]
    public void PooledFactory_ReusesDisposedContextAndClearsTrackedEntities()
    {
        ServiceCollection services = new();
        services.AddModuleSqlServer<FactoryTestContext>("Server=localhost;Database=VigiloomTests;Integrated Security=true;TrustServerCertificate=true", pooled: true);
        using ServiceProvider provider = services.BuildServiceProvider();
        IDbContextFactory<FactoryTestContext> factory = provider.GetRequiredService<IDbContextFactory<FactoryTestContext>>();
        FactoryTestContext original;
        using (FactoryTestContext first = factory.CreateDbContext())
        {
            original = first;
            first.Add(new FactoryTestEntity { Id = 1 });
            Assert.HasCount(1, first.ChangeTracker.Entries());
        }
        using FactoryTestContext second = factory.CreateDbContext();
        Assert.AreSame(original, second);
        Assert.IsEmpty(second.ChangeTracker.Entries());
        Assert.AreEqual("VigiloomTests", second.Database.GetDbConnection().Database);
    }
    [TestMethod]
    public void AddModuleSqlServer_FactoryCreatesIndependentContexts_WithSqlServerProvider()
    {
        ServiceCollection services = new();
        services.AddModuleSqlServer<FactoryTestContext>(
            "Server=localhost;Database=VigiloomTests;Integrated Security=true;TrustServerCertificate=true");

        using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);
        IDbContextFactory<FactoryTestContext> factory = provider.GetRequiredService<IDbContextFactory<FactoryTestContext>>();

        using FactoryTestContext first = factory.CreateDbContext();
        using FactoryTestContext second = factory.CreateDbContext();

        Assert.AreNotSame(first, second);
        Assert.AreEqual("Microsoft.EntityFrameworkCore.SqlServer", first.Database.ProviderName);
        Assert.AreEqual("VigiloomTests", first.Database.GetDbConnection().Database);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void AddModuleSqlServer_EmptyConnectionString_IsRejected(string? connectionString)
    {
        ServiceCollection services = new();

        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => services.AddModuleSqlServer<FactoryTestContext>(connectionString!));

        Assert.AreEqual("connectionString", exception.ParamName);
    }

    // This context has no product model and never opens a database connection.
    public sealed class FactoryTestContext(DbContextOptions<FactoryTestContext> options) : DbContext(options)
    {
        public DbSet<FactoryTestEntity> Entities => Set<FactoryTestEntity>();
    }
    public sealed class FactoryTestEntity { public int Id { get; set; } }
}
