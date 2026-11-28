using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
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
    public Task TimelineFailureRollsBackBothServicesAndQuota() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var logsOptions = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            var quotaOptions = new DbContextOptionsBuilder<LogAdmissionDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options;
            var operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (var db = new CentralLogsDbContext(logsOptions)) await db.Database.MigrateAsync(token);
            await using (var db = new LogAdmissionDbContext(quotaOptions)) await db.Database.MigrateAsync(token);
            await using (var db = new OperationsDbContext(operationsOptions))
            {
                await db.Database.MigrateAsync(token);
                await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER operations.FailTimeline ON operations.TimelineRecords INSTEAD OF INSERT AS THROW 51009, 'test failure', 1", token);
            }
            var source = Guid.CreateVersion7();
            var item = new ApplicationLogItem(DateTimeOffset.UtcNow, false, false, null, null, [1]);
            ApplicationLogSubmission For(Guid service) => new(source, service, null, [], [], "", "", [item]);
            var batch = new[] { For(Guid.CreateVersion7()), For(Guid.CreateVersion7()) };
            var ingestion = new ApplicationLogIngestion(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), new TimelineWriter());
            await Assert.ThrowsAsync<DbUpdateException>(() => ingestion.ReceiveBatchAsync(batch, token));
            await using (var db = new CentralLogsDbContext(logsOptions))
            {
                Assert.AreEqual(0, await db.LogRecords.CountAsync(token));
                Assert.AreEqual(0, await db.LogContexts.CountAsync(token));
            }
            await using (var db = new LogAdmissionDbContext(quotaOptions))
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM logquota.Buckets").SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task QuotaRejectionRollsBackLogAndTimeline() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var logsOptions = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            var quotaOptions = new DbContextOptionsBuilder<LogAdmissionDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options;
            var operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (var db = new CentralLogsDbContext(logsOptions)) await db.Database.MigrateAsync(token);
            await using (var db = new LogAdmissionDbContext(quotaOptions)) await db.Database.MigrateAsync(token);
            await using (var db = new OperationsDbContext(operationsOptions)) await db.Database.MigrateAsync(token);
            var quota = new PooledDbContextFactory<LogAdmissionDbContext>(quotaOptions);
            Assert.IsNotNull(await QuotaPolicyStore.UpdateLogAsync(quota, new(1, 1, 1, 1), "", Guid.CreateVersion7(),
                (_, _, _, _) => Task.CompletedTask, token));
            var source = Guid.CreateVersion7();
            var service = Guid.CreateVersion7();
            var item = new ApplicationLogItem(DateTimeOffset.UtcNow, false, false, null, null, [1]);
            var submission = new ApplicationLogSubmission(source, service, null, [], [], "", "", [item]);
            var ingestion = new ApplicationLogIngestion(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), new TimelineWriter());
            Assert.AreEqual(LogReceiptStatus.Accepted, (await ingestion.ReceiveAsync(submission, token)).Status);
            await using (var db = new LogAdmissionDbContext(quotaOptions))
                await db.Database.ExecuteSqlRawAsync("UPDATE logquota.Buckets SET Microtokens = 0, LastRefill = DATEADD(hour, 1, SYSDATETIMEOFFSET())", token);
            Assert.AreEqual(LogReceiptStatus.RateLimited, (await ingestion.ReceiveAsync(submission, token)).Status);
            await using (var db = new CentralLogsDbContext(logsOptions))
            {
                Assert.AreEqual(1, await db.LogRecords.CountAsync(token));
                Assert.AreEqual(1, await db.LogContexts.CountAsync(token));
            }
            await using (var db = new OperationsDbContext(operationsOptions))
                Assert.AreEqual(1, await db.Set<TimelineRecord>().CountAsync(token));
        }, context.CancellationToken);
}
