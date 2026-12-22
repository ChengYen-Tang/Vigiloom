using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Infrastructure.Tests.Work;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TransactionalWorkTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task DuplicateDeliveryAndFailureDoNotDuplicateBusinessChanges() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using (SqlCommand setup = connection.CreateCommand())
            {
                setup.CommandText = "CREATE TABLE scheduling.TestWorkEffects (Value int NOT NULL)";
                await setup.ExecuteNonQueryAsync(token);
            }

            bool fail = true;
            TransactionalWorkHandler handler = new(database.ConnectionString, async (_, db, transaction, ct) =>
            {
                await using SqlCommand insert = db.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO scheduling.TestWorkEffects VALUES (1)";
                await insert.ExecuteNonQueryAsync(ct);
                if (fail) throw new InvalidOperationException("Failed work");
                return "done";
            });
            ServiceWork work = new("inventory", "device-123", Guid.CreateVersion7().ToString("D"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(work, token));
            fail = false;
            string?[] results = await Task.WhenAll(handler.ExecuteAsync(work, token), handler.ExecuteAsync(work, token));
            Assert.AreSequenceEqual(new[] { "done", "done" }, results);
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(work with { Payload = "different" }, token));
            await using SqlCommand count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM scheduling.TestWorkEffects";
            Assert.AreEqual(1, (int)(await count.ExecuteScalarAsync(token))!);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task IndependentDeliveryCanCommitWhileAnotherDeliveryIsRunning() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);

            ServiceWork first = new("inventory", "first", Guid.CreateVersion7().ToString("D"));
            ServiceWork second = new("inventory", "second", Guid.CreateVersion7().ToString("D"));
            TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TransactionalWorkHandler handler = new(database.ConnectionString, async (work, _, _, ct) =>
            {
                if (work.DeliveryId == first.DeliveryId)
                {
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                }
                return work.Payload;
            });

            Task<string?> firstRun = handler.ExecuteAsync(first, token);
            Task<string?>? secondRun = null;
            try
            {
                await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                secondRun = handler.ExecuteAsync(second, token);
                Assert.AreEqual(second.Payload, await secondRun.WaitAsync(TimeSpan.FromSeconds(5), token));
            }
            finally
            {
                releaseFirst.TrySetResult();
                await firstRun;
                if (secondRun is not null) await secondRun;
            }
            Assert.AreEqual(first.Payload, await firstRun);
        }, TestContext.CancellationToken);
}
