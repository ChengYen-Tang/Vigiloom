using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Operations;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostObservationReceiverTests(TestContext context)
{
    [TestMethod]
    public Task ReadsSqlTimeAfterWaitingForAReplayPolicyUpdate() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using HostMonitoringDbContext writer = new(options);
            await writer.Database.MigrateAsync(token);
            await HostMonitoringDataMigration.InitializeFreshAsync(factory, token);

            await using HostMonitoringDbContext observer = new(options);
            await using IDbContextTransaction policyUpdate = await writer.Database.BeginTransactionAsync(token);
            int session = await writer.Database.SqlQueryRaw<int>("SELECT CONVERT(int, @@SPID) AS [Value]").SingleAsync(token);
            Assert.AreEqual(1, await writer.Database.ExecuteSqlRawAsync("""
                UPDATE [agent].[ReplayPolicies] SET [ReplayWindowSeconds] = 3600 WHERE [Scope] = 1
                """, token));

            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            byte[] payload = AgentMetricBatchCodec.Serialize(new AgentMetricBatch(AgentMetricBatchCodec.SchemaVersion,
                Guid.CreateVersion7(), now, [new(Guid.CreateVersion7(), now, AgentMetricKind.CpuTotalPercent, "cpu", null, 42)]));
            HostObservationReceiver receiver = new(factory, TimeProvider.System);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            Task<BatchReceiptStatus> waiting = receiver.ReceiveAsync(identity, payload, deadline.Token);
            try
            {
                while (!await observer.Database.SqlQuery<int>($"""
                    SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests
                    WHERE blocking_session_id = {session} AND database_id = DB_ID()
                    """).AnyAsync(count => count > 0, deadline.Token))
                    await Task.Delay(20, deadline.Token);

                Assert.AreEqual(1, await writer.Database.ExecuteSqlRawAsync("""
                    UPDATE [agent].[ReplayPolicies] SET [InboxSettingsChangedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                    WHERE [Scope] = 1
                    """, deadline.Token));
                await policyUpdate.CommitAsync(deadline.Token);
                Assert.AreEqual(BatchReceiptStatus.Accepted, await waiting);
            }
            finally
            {
                await deadline.CancelAsync();
                try { await waiting; }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            }
        }, context.CancellationToken);

    [TestMethod]
    public Task UpgradeRetainsReceiptsAndAcceptsNewBatchesWhileAnotherAgentIsLocked() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            Guid otherAgent = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid lockedBatch = Guid.CreateVersion7();
            await using (HostMonitoringDbContext seed = await factory.CreateDbContextAsync(token))
            {
                await seed.GetService<IMigrator>().MigrateAsync("20261208164019_AgentFeatureControls", token);
                seed.ReceivedBatches.Add(new ReceivedBatch(otherAgent, lockedBatch, new byte[32], now, now, 1, 200));
                for (int i = 0; i < 30; i++)
                    seed.ReceivedBatches.Add(new ReceivedBatch(Guid.CreateVersion7(), Guid.CreateVersion7(), new byte[32], now, now, 1, 200));
                seed.ReceivedBatches.Add(new ReceivedBatch(identity.AgentId, Guid.CreateVersion7(), new byte[32], now, now, 1, 123));
                seed.InboxStates.Add(new HostInboxState { Id = identity.AgentId, DeviceId = identity.DeviceId, DeviceGeneration = identity.DeviceGeneration });
                await seed.SaveChangesAsync(token);
                Assert.AreEqual(1, await seed.Database.ExecuteSqlAsync($"""
                    UPDATE agent.HostInboxStates SET InboxReceiptCount = 1000000, InboxReceiptPayloadBytes = 4294967296
                    WHERE Id = {identity.AgentId}
                    """, token));
                await seed.Database.MigrateAsync(token);
                await seed.Database.ExecuteSqlRawAsync("UPDATE STATISTICS [agent].[ReceivedBatches] WITH FULLSCAN", token);
            }
            HostObservationReceiver receiver = new(factory, TimeProvider.System);
            AgentMetricPoint point = new(Guid.CreateVersion7(), now, AgentMetricKind.CpuTotalPercent, "cpu", null, 42);
            byte[] payload = AgentMetricBatchCodec.Serialize(new AgentMetricBatch(AgentMetricBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, [point]));
            await using (HostMonitoringDbContext locked = await factory.CreateDbContextAsync(token))
            await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await locked.Database.BeginTransactionAsync(token))
            {
                Assert.AreEqual(1, await locked.Database.ExecuteSqlAsync($"""
                    UPDATE [agent].[ReceivedBatches] WITH (ROWLOCK) SET [ByteCount] = 201
                    WHERE [AgentId] = {otherAgent} AND [BatchId] = {lockedBatch}
                    """, token));
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, payload, deadline.Token));
                Assert.AreEqual(BatchReceiptStatus.AlreadyAccepted, await receiver.ReceiveAsync(identity, payload, deadline.Token));
                await transaction.RollbackAsync(token);
            }
            await using HostMonitoringDbContext snapshot = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(2, await snapshot.ReceivedBatches.CountAsync(row => row.AgentId == identity.AgentId, token));
        }, context.CancellationToken);

    [TestMethod]
    public Task StoresAndDeduplicatesBatchesAndTheirItems() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using (HostMonitoringDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                AgentReplayPolicy policy = new();
                DateTimeOffset policyTime = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
                policy.InitializeFresh(policyTime);
                policy.BeginCleanupCutover(policyTime);
                db.ReplayPolicies.Add(policy);
                AgentReplayGeneration previous = policy.ChangeInboxSettings(2 * 60 * 60, policy.ReceiptRetentionDays, policyTime)!;
                db.ReplayGenerations.Add(previous);
                await db.SaveChangesAsync(token);
            }
            HostObservationReceiver receiver = new(factory, TimeProvider.System);
            Guid agentId = Guid.CreateVersion7();
            RegisteredAgentIdentity identity = new(agentId, Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentMetricPoint item = new(Guid.CreateVersion7(), now, AgentMetricKind.CpuTotalPercent, "cpu", null, 42);
            AgentMetricBatch batch = new(AgentMetricBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, [item]);
            byte[] data = AgentMetricBatchCodec.Serialize(batch);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, data, token));
            Assert.AreEqual(BatchReceiptStatus.AlreadyAccepted, await receiver.ReceiveAsync(identity, data, token));
            Assert.AreEqual(BatchReceiptStatus.Unauthorized, await receiver.ReceiveAsync(identity with { DeviceGeneration = 2 }, data, token));
            byte[] expired = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7(), EnqueuedAt = now.AddDays(-2) });
            Assert.AreEqual(BatchReceiptStatus.Expired, await receiver.ReceiveAsync(identity, expired, token));
            await using (HostMonitoringDbContext rejected = await factory.CreateDbContextAsync(token))
            {
                HostInboxState state = await rejected.InboxStates.SingleAsync(token);
                Assert.AreEqual(AgentReplayIssue.Expired, state.LastReplayIssue);
                Assert.IsNotNull(state.ReplayClockFloor);
            }
            byte[] future = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7(), EnqueuedAt = now.AddMinutes(10) });
            Assert.AreEqual(BatchReceiptStatus.TimestampAhead, await receiver.ReceiveAsync(identity, future, token));
            byte[] changed = AgentMetricBatchCodec.Serialize(batch with { Items = [item with { Value = 43 }] });
            Assert.AreEqual(BatchReceiptStatus.Conflict, await receiver.ReceiveAsync(identity, changed, token));
            byte[] repeatedItem = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7() });
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, repeatedItem, token));
            byte[] fromPreviousWindow = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7(), EnqueuedAt = now.AddHours(-3) });
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, fromPreviousWindow, token));
            byte[] conflictingItem = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7(), Items = [item with { Value = 43 }] });
            Assert.AreEqual(BatchReceiptStatus.Conflict, await receiver.ReceiveAsync(identity, conflictingItem, token));
            byte[] concurrent = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7() });
            BatchReceiptStatus[] results = await Task.WhenAll(receiver.ReceiveAsync(identity, concurrent, token), receiver.ReceiveAsync(identity, concurrent, token));
            Assert.AreSequenceEqual(new[] { BatchReceiptStatus.Accepted, BatchReceiptStatus.AlreadyAccepted }, results, SequenceOrder.InAnyOrder);
            AgentMetricPoint newItem = item with { MessageId = Guid.CreateVersion7() };
            byte[] first = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7(), Items = [newItem] });
            byte[] second = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7(), Items = [newItem] });
            BatchReceiptStatus[] repeatedResults = await Task.WhenAll(receiver.ReceiveAsync(identity, first, token), receiver.ReceiveAsync(identity, second, token));
            Assert.IsTrue(repeatedResults.All(result => result == BatchReceiptStatus.Accepted));
            await using HostMonitoringDbContext snapshot = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(2, await snapshot.HostMetrics.CountAsync(token));
            Assert.AreEqual(6, await snapshot.ReceivedBatches.CountAsync(token));
            Assert.IsTrue(await snapshot.ReceivedBatches.AllAsync(x => x.TrustedReceivedAt != null && x.RetainUntil != null, token));
            TestLogSink sink = new();
            HostObservationReceiver logReceiver = new(factory, TimeProvider.System, sink);
            Guid logId = Guid.CreateVersion7();
            AgentLogRecord record = new(logId, now, "message", null, null, null, null, null);
            AgentLogBatch log = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), AgentLogSourceKind.Journal, "System", 1, [record]);
            byte[] logBytes = AgentLogBatchCodec.Serialize(log);
            HostInboxState beforeLog = await snapshot.InboxStates.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(BatchReceiptStatus.Unavailable, await logReceiver.ReceiveAsync(identity, logBytes, token));
            HostInboxState pendingLog = await snapshot.InboxStates.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(beforeLog.LastBatchReceiptRowId, pendingLog.LastBatchReceiptRowId);
            byte[] changedLog = AgentLogBatchCodec.Serialize(log with { Items = [record with { Content = "changed" }] });
            Assert.AreEqual(BatchReceiptStatus.Conflict, await logReceiver.ReceiveAsync(identity, changedLog, token));
            byte[] crossType = AgentMetricBatchCodec.Serialize(batch with { BatchId = Guid.CreateVersion7(), Items = [item with { MessageId = logId }] });
            Assert.AreEqual(BatchReceiptStatus.Conflict, await logReceiver.ReceiveAsync(identity, crossType, token));
            Assert.AreEqual(BatchReceiptStatus.Accepted, await logReceiver.ReceiveAsync(identity, logBytes, token));
            Assert.AreEqual(BatchReceiptStatus.AlreadyAccepted, await logReceiver.ReceiveAsync(identity, logBytes, token));
            Assert.AreEqual(2, sink.Calls);
            Assert.AreEqual(1, sink.StoredBatches);

            AgentRuntimeMessage runtime = new(Guid.CreateVersion7(), AgentBatchCodec.RuntimeKind, now, "Linux", "X64", ".NET 11");
            AgentBatch runtimeBatch = new(AgentBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, [runtime]);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, AgentBatchCodec.Serialize(runtimeBatch), token));
            AgentBatch repeatedRuntime = runtimeBatch with { BatchId = Guid.CreateVersion7() };
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, AgentBatchCodec.Serialize(repeatedRuntime), token));
            AgentBatch runtimeWithLogId = repeatedRuntime with { BatchId = Guid.CreateVersion7(), Items = [runtime with { MessageId = logId }] };
            Assert.AreEqual(BatchReceiptStatus.Conflict, await receiver.ReceiveAsync(identity, AgentBatchCodec.Serialize(runtimeWithLogId), token));
            AgentMetricBatch metricsWithRuntimeId = batch with { BatchId = Guid.CreateVersion7(), Items = [item with { MessageId = runtime.MessageId }] };
            Assert.AreEqual(BatchReceiptStatus.Conflict, await receiver.ReceiveAsync(identity, AgentMetricBatchCodec.Serialize(metricsWithRuntimeId), token));

            // A full batch reuses one metric ID on this Agent and a different Agent's runtime ID.
            RegisteredAgentIdentity other = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            AgentRuntimeMessage otherRuntime = runtime with { MessageId = Guid.CreateVersion7() };
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(other, AgentBatchCodec.Serialize(
                runtimeBatch with { Items = [otherRuntime] }), token));
            AgentMetricPoint[] largeItems = [item, .. Enumerable.Range(0, AgentBatchCodec.MaximumItems - 2)
                .Select(_ => item with { MessageId = Guid.CreateVersion7() }), item with { MessageId = otherRuntime.MessageId }];
            AgentMetricBatch large = batch with { BatchId = Guid.CreateVersion7(), Items = largeItems };
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, AgentMetricBatchCodec.Serialize(large), token));
            Assert.AreEqual(AgentBatchCodec.MaximumItems - 1, await snapshot.HostMetrics.CountAsync(x => x.BatchId == large.BatchId, token));
            Assert.AreEqual(1, await snapshot.HostMetrics.Where(x => x.BatchId == large.BatchId).MinAsync(x => x.Ordinal, token));
            AgentMetricBatch conflictingLarge = large with
            {
                BatchId = Guid.CreateVersion7(),
                Items = [item with { Value = 43 }, .. largeItems.AsSpan(1)]
            };
            Assert.AreEqual(BatchReceiptStatus.Conflict, await receiver.ReceiveAsync(identity, AgentMetricBatchCodec.Serialize(conflictingLarge), token));
            Assert.IsFalse(await snapshot.ReceivedBatches.AnyAsync(x => x.AgentId == identity.AgentId && x.BatchId == conflictingLarge.BatchId, token));
            Assert.AreEqual(BatchReceiptStatus.Conflict, await receiver.ReceiveAsync(other, AgentMetricBatchCodec.Serialize(large), token));
            Assert.IsFalse(await snapshot.ReceivedBatches.AnyAsync(x => x.AgentId == other.AgentId && x.BatchId == large.BatchId, token));

            DateTimeOffset original = await snapshot.HostLogMessageIds.Where(x => x.AgentId == identity.AgentId && x.MessageId == logId)
                .Select(x => x.ReceivedAt).SingleAsync(token);
            AgentLogRecord[] mixed = [record, .. Enumerable.Range(1, AgentLogBatchCodec.MaximumItems - 1)
                .Select(_ => record with { MessageId = Guid.CreateVersion7() })];
            byte[] mixedPayload = AgentLogBatchCodec.Serialize(log with { BatchId = Guid.CreateVersion7(), Items = mixed });
            Assert.AreEqual(BatchReceiptStatus.Accepted, await logReceiver.ReceiveAsync(identity, mixedPayload, token));
            Assert.AreEqual(BatchReceiptStatus.AlreadyAccepted, await logReceiver.ReceiveAsync(identity, mixedPayload, token));
            Dictionary<Guid, DateTimeOffset> retained = await snapshot.HostLogMessageIds.Where(x => x.AgentId == identity.AgentId)
                .ToDictionaryAsync(x => x.MessageId, x => x.ReceivedAt, token);
            Assert.AreEqual(original, retained[logId]);
            Assert.HasCount(mixed.Length, retained);
            Assert.IsTrue(mixed.All(item => retained.ContainsKey(item.MessageId)));

            GateLogSink gate = new();
            HostObservationReceiver delayedReceiver = new(factory, TimeProvider.System, gate);
            AgentLogBatch delayed = log with { BatchId = Guid.CreateVersion7(), Items = [record with { MessageId = Guid.CreateVersion7() }] };
            Task<BatchReceiptStatus> delivery = delayedReceiver.ReceiveAsync(identity, AgentLogBatchCodec.Serialize(delayed), token);
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await using (HostMonitoringDbContext otherDb = await factory.CreateDbContextAsync(token))
            {
                await otherDb.ReceivedBatches.Where(x => x.AgentId == agentId && x.BatchId == delayed.BatchId).ExecuteDeleteAsync(token);
                ReceivedBatch? replacement = new(agentId, delayed.BatchId, new byte[32], now, now, 1, 1);
                otherDb.ReceivedBatches.Add(replacement);
                otherDb.Entry(replacement).Property("PendingDelivery").CurrentValue = true;
                await otherDb.SaveChangesAsync(token);
            }
            gate.Release.TrySetResult();
            Assert.AreEqual(BatchReceiptStatus.Conflict, await delivery);
            await using HostMonitoringDbContext final = await factory.CreateDbContextAsync(token);
            Assert.IsTrue(await final.ReceivedBatches.AnyAsync(x => x.BatchId == delayed.BatchId && EF.Property<bool>(x, "PendingDelivery"), token));
        }, context.CancellationToken);

    [TestMethod]
    public Task MetricAndLogInsertsRollBackWhenTheReceiptCannotBeSaved() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await HostTestDatabase.InitializeAsync(database.ConnectionString, token);
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            HostObservationReceiver receiver = new(factory, TimeProvider.System);
            RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentMetricPoint[] points = Enumerable.Range(0, 65).Select(ordinal => ordinal % 2 == 0
                ? new AgentMetricPoint(Guid.CreateVersion7(), now.AddTicks(ordinal), AgentMetricKind.CpuTotalPercent, "CPU", null, ordinal + 0.125)
                : new AgentMetricPoint(Guid.CreateVersion7(), now.AddTicks(ordinal), AgentMetricKind.DiskReadBytesPerSecond,
                    new string('磁', 128), new string('碟', 256), ordinal + 0.125)).ToArray();
            Guid batchId = Guid.CreateVersion7();
            byte[] payload = AgentMetricBatchCodec.Serialize(new(AgentMetricBatchCodec.SchemaVersion, batchId, now, points));
            await using HostMonitoringDbContext snapshot = await factory.CreateDbContextAsync(token);
            await snapshot.Database.ExecuteSqlRawAsync("""
                ALTER TABLE [agent].[ReceivedBatches] ADD CONSTRAINT [CK_TestReceiptFailure] CHECK ([ByteCount] = 0);
                """, token);

            await Assert.ThrowsExactlyAsync<DbUpdateException>(() => receiver.ReceiveAsync(identity, payload, token));
            AgentLogRecord log = new(Guid.CreateVersion7(), now, "test", null, null, null, null, null);
            byte[] logPayload = AgentLogBatchCodec.Serialize(new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), AgentLogSourceKind.Journal, "System", 1, [log]));
            TestLogSink sink = new();
            HostObservationReceiver logReceiver = new(factory, TimeProvider.System, sink);
            await Assert.ThrowsExactlyAsync<DbUpdateException>(() => logReceiver.ReceiveAsync(identity, logPayload, token));
            Assert.AreEqual(0, sink.Calls);
            Assert.IsFalse(await snapshot.HostLogMessageIds.AnyAsync(token));
            Assert.IsFalse(await snapshot.HostMetrics.AnyAsync(token));
            Assert.IsFalse(await snapshot.ReceivedBatches.AnyAsync(token));

            await snapshot.Database.ExecuteSqlRawAsync("ALTER TABLE [agent].[ReceivedBatches] DROP CONSTRAINT [CK_TestReceiptFailure];", token);
            Assert.AreEqual(BatchReceiptStatus.Accepted, await receiver.ReceiveAsync(identity, payload, token));
            HostMetric[] saved = await snapshot.HostMetrics.AsNoTracking().Where(metric => metric.BatchId == batchId)
                .OrderBy(metric => metric.Ordinal).ToArrayAsync(token);
            Assert.HasCount(points.Length, saved);
            for (int ordinal = 0; ordinal < points.Length; ordinal++)
            {
                Assert.AreEqual(ordinal, saved[ordinal].Ordinal);
                Assert.AreEqual(points[ordinal].MessageId, saved[ordinal].MessageId);
                Assert.IsTrue(saved[ordinal].Matches(points[ordinal]));
            }
        }, context.CancellationToken);

    private sealed class TestLogSink : IHostLogSink
    {
        public int Calls { get; private set; }
        public int StoredBatches { get; private set; }
        public Task<LogReceipt> ReceiveAsync(RegisteredAgentIdentity identity, AgentLogBatch batch, CancellationToken token)
        {
            Calls++;
            if (Calls == 1) StoredBatches++;
            // The first call models an Operations commit whose response was lost.
            return Task.FromResult(new LogReceipt(Calls == 1 ? LogReceiptStatus.Busy : LogReceiptStatus.Accepted));
        }
    }

    private sealed class GateLogSink : IHostLogSink
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<LogReceipt> ReceiveAsync(RegisteredAgentIdentity identity, AgentLogBatch batch, CancellationToken token)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new(LogReceiptStatus.Accepted);
        }
    }
}
