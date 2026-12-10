using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.ApplicationLogs;
using Vigiloom.Operations.LogAdmission;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;
using Admission = Vigiloom.Operations.LogAdmission.LogAdmission;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class LogAdmissionTests(TestContext context)
{
    [TestMethod]
    public Task Admit_RefillsFromNewPolicyTimestamp_MatchesTokenBucketArithmetic() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            PooledDbContextFactory<LogAdmissionDbContext> contexts = CreateFactory(database.ConnectionString);
            await using LogAdmissionDbContext db = await contexts.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            LogSource source = new(LogSourceKind.Agent, Guid.CreateVersion7());
            Assert.AreEqual(LogAdmissionStatus.Accepted, (await AdmitAsync(database.ConnectionString, source, 1, token)).Status);

            LogQuotaValues limits = new(7, 10_000_000, 5, 10_000_000);
            Assert.IsNotNull(await QuotaPolicyStore.UpdateLogAsync(contexts, limits, "", Guid.CreateVersion7(),
                (_, _, _, _) => Task.CompletedTask, token));
            DateTimeOffset policyTime = new DateTimeOffset(DateTime.UtcNow.Date).AddDays(-1).AddTicks(7);
            DateTimeOffset previous = policyTime.AddTicks(-5);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE logquota.Policies SET UpdatedAt = {policyTime};
                UPDATE logquota.Buckets SET Microtokens = 1000000, LastRefill = {previous};
                """, token);

            Assert.AreEqual(LogAdmissionStatus.Accepted, (await AdmitAsync(database.ConnectionString, source, 1, token)).Status);

            byte[] version = await db.Database.SqlQueryRaw<byte[]>("SELECT Version AS [Value] FROM logquota.Policies").SingleAsync(token);
            Bucket[] buckets = await db.Database.SqlQueryRaw<Bucket>("SELECT Kind, Microtokens, LastRefill, PolicyVersion FROM logquota.Buckets").ToArrayAsync(token);
            Assert.HasCount(2, buckets);
            foreach (Bucket bucket in buckets)
            {
                int rate = bucket.Kind == 0 ? limits.GlobalRate : limits.SourceRate;
                int burst = bucket.Kind == 0 ? limits.GlobalBurst : limits.SourceBurst;
                TokenBucket.State expected = TokenBucket.Refill(new(TokenBucket.Unit, previous, [], true),
                    burst, rate, version, policyTime, bucket.LastRefill);
                Assert.AreEqual(expected.Tokens - TokenBucket.Unit, bucket.Microtokens);
                Assert.AreSequenceEqual(version, bucket.PolicyVersion);
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task Admit_ConcurrentAgentAndApplicationShareGlobalLimit_DebitsOnlyOne() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            PooledDbContextFactory<LogAdmissionDbContext> contexts = CreateFactory(database.ConnectionString);
            await using LogAdmissionDbContext db = await contexts.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            Assert.IsNotNull(await QuotaPolicyStore.UpdateLogAsync(contexts, new(1, 1, 1, 1), "", Guid.CreateVersion7(),
                (_, _, _, _) => Task.CompletedTask, token));
            // Set the refill timestamp ahead of both admissions so the winning debit cannot refill.
            DateTimeOffset refillAt = DateTimeOffset.UtcNow.AddHours(1).AddTicks(9);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO logquota.Buckets (Kind, SourceId, Microtokens, LastRefill, PolicyVersion)
                SELECT 0, '00000000-0000-0000-0000-000000000000', 1000000, {refillAt}, Version
                FROM logquota.Policies;
                """, token);

            await using IDbContextTransaction blocker = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.LogAdmission', @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 0;
                IF @result < 0 THROW 51000, 'Could not acquire test quota lock.', 1;
                """, token);
            Task<LogAdmissionResult[]> waiting = Task.WhenAll(
                AdmitAsync(database.ConnectionString, new(LogSourceKind.Agent, Guid.CreateVersion7()), 1, token),
                AdmitAsync(database.ConnectionString, new(LogSourceKind.Application, Guid.CreateVersion7()), 1, token));
            DateTimeOffset before;
            LogAdmissionResult[] results;
            try
            {
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                while (await db.Database.SqlQueryRaw<int>("""
                    SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks
                    WHERE resource_database_id = DB_ID() AND resource_type = 'APPLICATION' AND request_status = 'WAIT'
                    """).SingleAsync(deadline.Token) != 2)
                    await Task.Delay(10, deadline.Token);
                before = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT SYSDATETIMEOFFSET() AS [Value]").SingleAsync(deadline.Token);
            }
            finally
            {
                await blocker.RollbackAsync(CancellationToken.None);
                results = await waiting;
            }
            DateTimeOffset after = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT SYSDATETIMEOFFSET() AS [Value]").SingleAsync(token);

            Assert.ContainsSingle(result => result.Status == LogAdmissionStatus.Accepted, results);
            LogAdmissionResult denied = results.Single(result => result.Status == LogAdmissionStatus.RateLimited);
            long minimumWait = TokenBucket.RetryMicroseconds(TokenBucket.Unit, 1, refillAt, after);
            long maximumWait = TokenBucket.RetryMicroseconds(TokenBucket.Unit, 1, refillAt, before);
            Assert.IsInRange(TimeSpan.FromMicroseconds(minimumWait), TimeSpan.FromMicroseconds(maximumWait), denied.RetryAfter!.Value);
            Bucket[] buckets = await db.Database.SqlQueryRaw<Bucket>("SELECT Kind, Microtokens, LastRefill, PolicyVersion FROM logquota.Buckets").ToArrayAsync(token);
            Assert.HasCount(2, buckets);
            Assert.IsTrue(buckets.All(bucket => bucket.Microtokens == 0));
        }, context.CancellationToken);

    [TestMethod]
    public Task Reserve_CancelledWhileWaiting_LeavesQuotaAvailableForAgent() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            PooledDbContextFactory<LogAdmissionDbContext> contexts = CreateFactory(database.ConnectionString);
            await using LogAdmissionDbContext db = await contexts.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            Assert.IsNotNull(await QuotaPolicyStore.UpdateLogAsync(contexts, new(1, 1, 1, 1), "", Guid.CreateVersion7(),
                (_, _, _, _) => Task.CompletedTask, token));
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO logquota.Buckets (Kind, SourceId, Microtokens, LastRefill, PolicyVersion)
                SELECT 0, '00000000-0000-0000-0000-000000000000', 1000000, DATEADD(hour, 1, SYSDATETIMEOFFSET()), Version
                FROM logquota.Policies;
                """, token);

            ApplicationLogIngestion ingestion = new(new PooledDbContextFactory<CentralLogsDbContext>(
                new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString).Options), new TimelineWriter());
            Guid applicationId = Guid.CreateVersion7();
            Assert.AreEqual(LogReceiptStatus.BatchTooLarge, (await ingestion.ReserveAsync(new(applicationId, 2), token)).Status);
            await using (IDbContextTransaction blocker = await db.Database.BeginTransactionAsync(token))
            {
                await db.Database.ExecuteSqlRawAsync("""
                    DECLARE @result int;
                    EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.LogAdmission', @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 0;
                    IF @result < 0 THROW 51000, 'Could not acquire test quota lock.', 1;
                    """, token);
                using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task<LogReceipt> reservation = ingestion.ReserveAsync(new(applicationId, 1), request.Token);
                try
                {
                    using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    while (await db.Database.SqlQueryRaw<int>("""
                        SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks
                        WHERE resource_database_id = DB_ID() AND resource_type = 'APPLICATION' AND request_status = 'WAIT'
                        """).SingleAsync(deadline.Token) != 1)
                        await Task.Delay(10, deadline.Token);
                }
                finally
                {
                    await request.CancelAsync();
                    try
                    {
                        await reservation;
                        Assert.Fail("The cancelled reservation returned a quota result.");
                    }
                    catch (OperationCanceledException) when (request.IsCancellationRequested) { }
                    catch (SqlException error) when (request.IsCancellationRequested && error.Number == 0) { }
                }
                await blocker.RollbackAsync(token);
            }

            LogSource agent = new(LogSourceKind.Agent, Guid.CreateVersion7());
            SqlConnectionStringBuilder freshSession = new(database.ConnectionString) { Pooling = false };
            Assert.AreEqual(LogAdmissionStatus.Accepted, (await AdmitAsync(freshSession.ConnectionString, agent, 1, token)).Status);
            LogReceipt denied = await ingestion.ReserveAsync(new(applicationId, 1), token);
            Assert.AreEqual(LogReceiptStatus.RateLimited, denied.Status);
            Assert.IsGreaterThan(TimeSpan.FromMinutes(55), denied.RetryAfter!.Value);
            Bucket[] buckets = await db.Database.SqlQueryRaw<Bucket>("SELECT Kind, Microtokens, LastRefill, PolicyVersion FROM logquota.Buckets").ToArrayAsync(token);
            Assert.HasCount(2, buckets);
            Assert.IsTrue(buckets.All(bucket => bucket.Microtokens == 0));
        }, context.CancellationToken);

    private static PooledDbContextFactory<LogAdmissionDbContext> CreateFactory(string connectionString) => new(
        new DbContextOptionsBuilder<LogAdmissionDbContext>().UseSqlServer(connectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options);

    private static async Task<LogAdmissionResult> AdmitAsync(string connectionString, LogSource source, int count, CancellationToken token)
    {
        await using SqlConnection connection = new(connectionString);
        await connection.OpenAsync(token);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        LogAdmissionResult result = await Admission.AdmitAsync(connection, transaction, source, count, token);
        if (result.Status == LogAdmissionStatus.Accepted) await transaction.CommitAsync(token);
        return result;
    }

    private sealed record Bucket(byte Kind, long Microtokens, DateTimeOffset LastRefill, byte[] PolicyVersion);
}
