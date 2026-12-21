using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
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
    public Task WaitingForTimelineDoesNotHoldTheSharedQuotaLock() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> logsOptions = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            DbContextOptions<LogAdmissionDbContext> quotaOptions = new DbContextOptionsBuilder<LogAdmissionDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options;
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (CentralLogsDbContext db = new(logsOptions)) await db.Database.MigrateAsync(token);
            await using (LogAdmissionDbContext db = new(quotaOptions)) await db.Database.MigrateAsync(token);
            await using OperationsDbContext blocker = new(operationsOptions);
            await blocker.Database.MigrateAsync(token);
            await using OperationsDbContext observer = new(operationsOptions);
            await using IDbContextTransaction held = await blocker.Database.BeginTransactionAsync(token);
            int session = await blocker.Database.SqlQueryRaw<int>("SELECT CONVERT(int, @@SPID) AS [Value]").SingleAsync(token);
            await blocker.Database.ExecuteSqlRawAsync("SELECT COUNT_BIG(*) FROM operations.TimelineRecords WITH (TABLOCKX, HOLDLOCK)", token);

            ApplicationLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), new TimelineWriter());
            ApplicationLogSubmission submission = new(Guid.CreateVersion7(), Guid.CreateVersion7(), null, [], [], "", "",
                [new(DateTimeOffset.UtcNow, false, false, null, null, [1])]);
            Task<LogReceipt> waiting = ingestion.ReceiveAsync(submission, token);
            try
            {
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                while (!await observer.Database.SqlQuery<int>($"""
                    SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE blocking_session_id = {session}
                    """).AnyAsync(count => count > 0, deadline.Token))
                    await Task.Delay(20, deadline.Token);

                Assert.AreEqual(1, await observer.Database.SqlQueryRaw<int>("""
                    SELECT APPLOCK_TEST(N'public', N'Vigiloom.LogAdmission', N'Exclusive', N'Session') AS [Value]
                    """).SingleAsync(deadline.Token));
                LogReceipt reservation = await ingestion.ReserveAsync(new(Guid.CreateVersion7(), 1), deadline.Token);
                Assert.AreEqual(LogReceiptStatus.Accepted, reservation.Status);
            }
            finally
            {
                await held.RollbackAsync(token);
                Assert.AreEqual(LogReceiptStatus.Accepted, (await waiting).Status);
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task TimelineFailureRollsBackBothServicesAndQuota() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> logsOptions = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            DbContextOptions<LogAdmissionDbContext> quotaOptions = new DbContextOptionsBuilder<LogAdmissionDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options;
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (CentralLogsDbContext db = new(logsOptions)) await db.Database.MigrateAsync(token);
            await using (LogAdmissionDbContext db = new(quotaOptions)) await db.Database.MigrateAsync(token);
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
            await using (LogAdmissionDbContext db = new(quotaOptions))
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM logquota.Buckets").SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task QuotaRejectionRollsBackLogAndTimeline() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> logsOptions = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            DbContextOptions<LogAdmissionDbContext> quotaOptions = new DbContextOptionsBuilder<LogAdmissionDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options;
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (CentralLogsDbContext db = new(logsOptions)) await db.Database.MigrateAsync(token);
            await using (LogAdmissionDbContext db = new(quotaOptions)) await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            PooledDbContextFactory<LogAdmissionDbContext> quota = new(quotaOptions);
            Assert.IsNotNull(await QuotaPolicyStore.UpdateLogAsync(quota, new(1, 1, 10, 10), "", Guid.CreateVersion7(),
                (_, _, _, _) => Task.CompletedTask, token));
            Guid source = Guid.CreateVersion7();
            Guid service = Guid.CreateVersion7();
            ApplicationLogItem item = new(DateTimeOffset.UtcNow, false, false, null, null, [1]);
            ApplicationLogSubmission submission = new(source, service, null, [], [], "", "", [item]);
            ApplicationLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(logsOptions), new TimelineWriter());
            ApplicationLogScope scope = new(service, null, [], "", [item]);
            ApplicationLogBatch mixed = new(source, [new([], "", [scope])]) { AdditionalRecordCount = 1 };
            Assert.AreEqual(LogReceiptStatus.BatchTooLarge, (await ingestion.ReceiveGroupedAsync(mixed, token)).Status);
            Guid second = Guid.CreateVersion7();
            ApplicationLogBatch stored = new(source, mixed.Resources);
            ApplicationLogBatch buffered = new(second, []) { AdditionalRecordCount = 1 };
            Assert.AreEqual(LogReceiptStatus.BatchTooLarge,
                (await ingestion.ReceiveSourcesAsync([stored, buffered with { AdditionalRecordCount = 2 }], token)).Status);
            await using (CentralLogsDbContext empty = new(logsOptions))
                Assert.AreEqual(0, await empty.LogRecords.CountAsync(token));
            await using (LogAdmissionDbContext empty = new(quotaOptions))
                Assert.AreEqual(0, await empty.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM logquota.Buckets").SingleAsync(token));
            Assert.AreEqual(LogReceiptStatus.Accepted, (await ingestion.ReceiveSourcesAsync([stored, buffered], token)).Status);
            await using (LogAdmissionDbContext db = new(quotaOptions))
            {
                Assert.AreEqual(3, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM logquota.Buckets").SingleAsync(token));
                await db.Database.ExecuteSqlAsync($"UPDATE logquota.Buckets SET Microtokens = 0, LastRefill = DATEADD(hour, 1, SYSDATETIMEOFFSET()) WHERE SourceId = {second}", token);
            }
            Assert.AreEqual(LogReceiptStatus.RateLimited,
                (await ingestion.ReceiveSourcesAsync([stored with { SourceId = Guid.CreateVersion7() }, buffered], token)).Status);
            await using (LogAdmissionDbContext db = new(quotaOptions))
            {
                Assert.AreEqual(3, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM logquota.Buckets").SingleAsync(token));
                await db.Database.ExecuteSqlRawAsync("UPDATE logquota.Buckets SET Microtokens = 0, LastRefill = DATEADD(hour, 1, SYSDATETIMEOFFSET())", token);
            }
            Assert.AreEqual(LogReceiptStatus.RateLimited, (await ingestion.ReceiveAsync(submission, token)).Status);
            await using (CentralLogsDbContext db = new(logsOptions))
            {
                Assert.AreEqual(1, await db.LogRecords.CountAsync(token));
                Assert.AreEqual(1, await db.LogContexts.CountAsync(token));
            }
            await using (OperationsDbContext db = new(operationsOptions))
                Assert.AreEqual(1, await db.Set<TimelineRecord>().CountAsync(token));
        }, context.CancellationToken);
}
