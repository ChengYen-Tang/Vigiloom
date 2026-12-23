using Vigiloom.Operations.Retention;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class WorkHistoryIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task SharedDatabaseIsExcludedBeforeRemoteCleanup() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using SchedulingDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            Guid id = Guid.CreateVersion7();
            DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-40);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts, CompletedAt)
                VALUES ({id}, {Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type}, {"{}"}, {old}, {old}, {2}, {1}, {old})
                """, token);

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(new WorkHistoryRetention(database.ConnectionString));
            await using WebApplication app = builder.Build();
            app.MapWorkHistoryEndpoints();
            await app.StartAsync(token);
            RemoteWorkHistory remote = new(app.GetTestClient());
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            BuildingBlocks.Operations.BackgroundHistoryResult first = await remote.CountAsync(cutoff, [], token);
            Assert.AreEqual(1L, first.Count);
            string[] excluded = [first.Database];
            Assert.AreEqual(0L, (await remote.CountAsync(cutoff, excluded, token)).Count);
            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                await db.Database.ExecuteSqlAsync($"DELETE FROM scheduling.Outbox WHERE MessageId = {id}", token);
                Assert.AreEqual(0L, (await remote.DeleteBatchAsync(cutoff, 500, excluded, token)).Count);
                await transaction.RollbackAsync(token);
            }
            Assert.AreEqual(1L, (await remote.DeleteBatchAsync(cutoff, 500, [], token)).Count);
        }, context.CancellationToken);
}
