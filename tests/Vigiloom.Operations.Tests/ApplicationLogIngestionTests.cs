using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.ApplicationLogs;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ApplicationLogIngestionTests(TestContext context)
{
    [TestMethod]
    public Task TimelineFailureRollsBackBothServices() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> logsOptions = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (CentralLogsDbContext db = new(logsOptions)) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = new(operationsOptions))
            {
                await db.Database.MigrateAsync(token);
                await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER operations.FailTimeline ON operations.TimelineRecords INSTEAD OF INSERT AS THROW 51009, 'test failure', 1", token);
            }
            Guid source = Guid.CreateVersion7();
            ApplicationLogItem item = new(DateTimeOffset.UtcNow, false, false, null, null, [1]);
            ApplicationLogSubmission For(Guid service) => new(source, service, null, [], [], "", "", [item]);
            ApplicationLogSubmission[] batch = [For(Guid.CreateVersion7()), For(Guid.CreateVersion7())];
            ApplicationLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), new TimelineWriter());
            await Assert.ThrowsAsync<DbUpdateException>(() => ingestion.ReceiveBatchAsync(batch, token));
            await using (CentralLogsDbContext db = new(logsOptions))
            {
                Assert.AreEqual(0, await db.LogRecords.CountAsync(token));
                Assert.AreEqual(0, await db.LogContexts.CountAsync(token));
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task LargeMultiServiceExportStoresLogsAndTimelineTogether() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> logsOptions = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (CentralLogsDbContext db = new(logsOptions)) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            Guid source = Guid.CreateVersion7();
            Guid service = Guid.CreateVersion7();
            ApplicationLogItem item = new(DateTimeOffset.UtcNow, false, false, null, null, [1]);
            ApplicationLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), new TimelineWriter());
            ApplicationLogScope scope = new(service, null, [], "", Enumerable.Repeat(item, 101).ToArray());
            ApplicationLogBatch first = new(source, [new([], "", [scope])]);
            Guid other = Guid.CreateVersion7();
            ApplicationLogBatch second = new(other, [new([], "", [scope with { ServiceId = other }])]);
            Assert.AreEqual(LogReceiptStatus.Accepted, (await ingestion.ReceiveSourcesAsync([first, second], token)).Status);
            await using (CentralLogsDbContext db = new(logsOptions))
            {
                Assert.AreEqual(202, await db.LogRecords.CountAsync(token));
                Assert.AreEqual(2, await db.LogContexts.CountAsync(token));
            }
            await using (OperationsDbContext db = new(operationsOptions))
                Assert.AreEqual(202, await db.Set<TimelineRecord>().CountAsync(token));
        }, context.CancellationToken);
}
