using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class PublicationDeliveryTests(TestContext context)
{
    [TestMethod]
    public Task PublicationDeliveryIsAppliedOnceAndRejectsConflictingPayload() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> scheduleOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using (SchedulingDbContext scheduling = new(scheduleOptions))
                await scheduling.Database.MigrateAsync(token);
            PooledDbContextFactory<ServiceObservabilityDbContext> contexts = new(options);
            ServiceSource source = new("source", new byte[32], DateTimeOffset.UtcNow);
            Guid serviceId = Guid.CreateVersion7();
            await using (ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source);
                db.Services.Add(MonitoredService.FromResource(serviceId, source.Id, "orders", "production", "Orders", DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }
            ApplicationStateProjection projection = new(contexts);
            Guid delivery = Guid.CreateVersion7();
            byte[] hash = SHA256.HashData([1]);
            await projection.InvalidatePublicationAsync(serviceId, token, delivery, hash);
            await projection.InvalidatePublicationAsync(serviceId, token, delivery, hash);
            await Assert.ThrowsAsync<InvalidOperationException>(() => projection.InvalidatePublicationAsync(serviceId, token, delivery, SHA256.HashData([2])));
            await using SchedulingDbContext verify = new(scheduleOptions);
            Assert.AreEqual(1, await verify.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.WorkReceipts WHERE MessageId = {delivery}").SingleAsync(token));
        }, context.CancellationToken);
}
