using System.Text;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Configuration;
using Microsoft.Data.Sqlite;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class DurableBatchQueueTests(TestContext context)
{
    [TestMethod]
    public void SecurityBatchesRequireFullValidationEvenWithLeadingSchema()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid id = Guid.CreateVersion7();
        BaselineResult result = new(Guid.CreateVersion7(), Guid.CreateVersion7(), "AAAAAAAAAAA=", "check", now,
            "Windows", BaselineOutcome.Pass, null);
        byte[] bytes = BaselineBatchCodec.Serialize(new(BaselineBatchCodec.SchemaVersion, id, now, [result]));
        QueuedBatch baseline = new(id, now, 1, bytes);
        Assert.IsTrue(AgentBatchClient.MatchesQueueEntry(baseline, out int schema));
        Assert.AreEqual(BaselineBatchCodec.SchemaVersion, schema);
        Assert.IsFalse(AgentBatchClient.MatchesQueueEntry(baseline with { Payload = bytes[..^1] }, out _));
        Assert.IsFalse(AgentBatchClient.MatchesQueueEntry(baseline with { RecordCount = 2 }, out _));

        string json = Encoding.UTF8.GetString(bytes);
        int comma = json.IndexOf(',');
        string reordered = "{" + json[(comma + 1)..^1] + "," + json[1..comma] + "}";
        Assert.IsTrue(AgentBatchClient.MatchesQueueEntry(baseline with { Payload = Encoding.UTF8.GetBytes(reordered) }, out schema));
        Assert.AreEqual(BaselineBatchCodec.SchemaVersion, schema);

        byte[] start = YaraStartBatchCodec.Serialize(new(YaraStartBatchCodec.SchemaVersion, id, now, Guid.CreateVersion7()));
        Assert.IsTrue(AgentBatchClient.MatchesQueueEntry(new(id, now, 1, start), out schema));
        Assert.AreEqual(YaraStartBatchCodec.SchemaVersion, schema);
    }

    [TestMethod]
    public void RpmInventoryNegotiatesNewSchemaWithoutChangingLegacyPackageData()
    {
        InventoryEntry package = new("lib:x86_64:0:1-1", "lib", "0:1-1", "x86_64");
        InventoryReadResult<InventoryEntry> read = new(InventoryReadStatus.Complete,
            [package with { RpmRelease = "fedora:42", RpmUpdates = [new("FEDORA-2026-test", "Moderate", "1-2")] }]);
        InventoryChunk enriched = RoundTrip(read);
        Assert.AreEqual(InventoryChunkCodec.RpmUpdateSchemaVersion, enriched.SchemaVersion);
        Assert.AreEqual("1-2", enriched.Items.Single().RpmUpdates!.Single().FixedVersion);
        InventoryChunk legacy = RoundTrip(InventoryCycle.WithoutRpmUpdates(read));
        Assert.AreEqual(InventoryChunkCodec.SchemaVersion, legacy.SchemaVersion);
        Assert.AreEqual(package, legacy.Items.Single());
        Assert.ThrowsExactly<ArgumentException>(() => InventoryChunkCodec.Serialize(enriched with { SchemaVersion = legacy.SchemaVersion }));

        static InventoryChunk RoundTrip(InventoryReadResult<InventoryEntry> result)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            QueuedBatch batch = InventoryChunkBuilder.Build(Guid.CreateVersion7(), 1, InventorySource.LinuxRpm, now, now,
                InventoryOutcome.Complete, result.Items).Single();
            Assert.IsTrue(InventoryChunkCodec.TryRead(batch.Payload, out InventoryChunk? chunk));
            Assert.IsNotNull(chunk);
            Assert.IsTrue(AgentBatchClient.MatchesQueueEntry(batch, out int schema));
            Assert.AreEqual(chunk.SchemaVersion, schema);
            return chunk;
        }
    }

    [TestMethod]
    public void ProcessSnapshotUsesOneFormatAcrossChunksAndRejectsInvalidSamples()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        InventoryEntry[] entries = Enumerable.Range(1, InventoryChunkCodec.MaximumItemsPerChunk + 1)
            .Select(id => new InventoryEntry($"p{id}", "worker", NumericId: (uint)id, ProcessStartedAt: now.AddMinutes(-1))).ToArray();
        ProcessUsage usage = new(now, 123, 200, 0, null);
        entries[^1] = entries[^1] with { Usage = usage };
        IReadOnlyList<QueuedBatch> batches = InventoryChunkBuilder.Build(Guid.CreateVersion7(), 1, InventorySource.HostProcesses,
            now, now, InventoryOutcome.Partial, entries, InventoryPartialReason.AccessDenied);
        Assert.HasCount(2, batches);
        foreach (QueuedBatch batch in batches)
        {
            Assert.IsTrue(AgentBatchClient.MatchesQueueEntry(batch, out int schema));
            Assert.AreEqual(InventoryChunkCodec.ProcessUsageSchemaVersion, schema);
        }
        Assert.IsTrue(InventoryChunkCodec.TryRead(batches[^1].Payload, out InventoryChunk? last));
        Assert.IsNotNull(last);
        Assert.AreEqual(usage, last.Items.Single().Usage);
        Assert.ThrowsExactly<ArgumentException>(() => InventoryChunkCodec.Serialize(last with { SchemaVersion = InventoryChunkCodec.ProcessSchemaVersion }));
        foreach (ProcessUsage invalid in new[] { usage with { SampledAt = now.AddSeconds(1) },
            usage with { SampledAt = now.AddMinutes(-2) }, usage with { CpuPercent = double.NaN },
            usage with { WorkingSetBytes = -1 }, usage with { DiskReadBytesPerSecond = -1 } })
            Assert.ThrowsExactly<ArgumentException>(() => InventoryChunkCodec.Serialize(last with { Items = [entries[^1] with { Usage = invalid }] }));
    }

    [TestMethod]
    [DataRow(InventorySource.LinuxRpm, 11L)]
    [DataRow(InventorySource.HostProcesses, 12L)]
    public async Task QueueKeepsFormatFenceUntilSnapshotAcknowledgement(InventorySource source, long format)
    {
        CancellationToken token = context.CancellationToken;
        string root = Path.Combine(AppContext.BaseDirectory, $"rpm-{Guid.CreateVersion7():N}");
        try
        {
            IdentityVault vault = new(root);
            Guid id = Guid.CreateVersion7();
            Guid snapshot = Guid.CreateVersion7();
            const string server = "https://localhost/";
            await using (IdentityVault.Session session = vault.Acquire())
                await session.WriteAsync(new IdentityState { AgentId = id, Server = server, MachineSecret = Convert.ToBase64String(new byte[32]).TrimEnd('=') }, token);
            AgentSettingsOwner owner = new(id, server, vault.StateDirectory);
            DurableBatchQueue queue = new(vault, id);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            InventoryEntry entry = source == InventorySource.LinuxRpm
                ? new("lib:x86_64:0:1-1", "lib", "0:1-1", "x86_64", RpmUpdates: [], RpmRelease: "fedora:42")
                : new("p1", "worker", NumericId: 1, ProcessStartedAt: now, Usage: new(now, 8192, 30));
            IReadOnlyList<QueuedBatch> batches = InventoryChunkBuilder.Build(snapshot, 1, source, now, now, InventoryOutcome.Complete, [entry]);
            Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueInventoryForOwnerAsync(batches, owner, source, 1, snapshot, token));
            Assert.AreEqual(format, QueueFormat());
            DurableBatchQueue reopened = new(vault, id);
            Assert.IsTrue(await reopened.AcknowledgeAsync(batches[0].BatchId, token));
            Assert.AreEqual(format, QueueFormat());
            InventorySourceStatus complete = new(source, 1, null, 1, InventoryOutcome.Complete, InventoryCompletion.Complete, null, snapshot);
            InventoryReconcileResult result = await reopened.ReconcileInventoryAsync(owner, new(source, 1, snapshot),
                new(InventoryStatusResultKind.Success, [complete], owner), token);
            Assert.AreEqual(InventoryReconcileResult.Completed, result);
            Assert.AreEqual(2L, QueueFormat());

            long QueueFormat()
            {
                using SqliteConnection connection = new(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(vault.StateDirectory, "transport.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
                }.ToString());
                connection.Open();
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version";
                return Convert.ToInt64(command.ExecuteScalar());
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task HeartbeatReleasesOnlyOldExpiredBatchesAndRestoresCapacity()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "agent-test-" + Guid.CreateVersion7().ToString("N"));
        try
        {
            IdentityVault vault = new(root);
            Guid id = Guid.CreateVersion7();
            DurableBatchQueue queue = new(vault, id, 4096, 4);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            QueuedBatch Batch(int age) => new(Guid.CreateVersion7(), now.AddDays(-age), 1, "abc"u8.ToArray());
            QueuedBatch expired = Batch(2), fresh = Batch(0), conflict = Batch(2), pending = Batch(2);
            Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueManyAsync([expired, fresh, conflict, pending], CancellationToken.None));
            Assert.IsTrue(await queue.QuarantineAsync(expired.BatchId, QueueRejection.Expired, CancellationToken.None));
            Assert.IsTrue(await queue.QuarantineAsync(fresh.BatchId, QueueRejection.Expired, CancellationToken.None));
            Assert.IsTrue(await queue.QuarantineAsync(conflict.BatchId, QueueRejection.Conflict, CancellationToken.None));
            await using (IdentityVault.Session lease = await vault.AcquireForTransportAsync(CancellationToken.None))
            {
                (QueueStatus status, Vigiloom.Contracts.Agent.AgentQuarantineBreakdown reasons) = queue.ReadDiagnosticsLocked(lease, now);
                Assert.AreEqual(new QueueStatus(9, 3, 2), status);
                Assert.AreEqual(1L, reasons.Expired);
                Assert.AreEqual(1L, reasons.Conflict);
            }
            Assert.AreEqual(pending.BatchId, (await queue.PeekAsync(CancellationToken.None))?.BatchId);
            Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueManyAsync([Batch(0)], CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task QueuePersistsUntilAcknowledged()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "agent-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Guid id = Guid.CreateVersion7();
            QueuedBatch batch = new(Guid.CreateVersion7(), DateTimeOffset.UtcNow, 1, Encoding.UTF8.GetBytes("sample"));
            DurableBatchQueue queue = new(new IdentityVault(root), id, 4096, 4);
            Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueManyAsync([batch], CancellationToken.None));
            DurableBatchQueue reopened = new(new IdentityVault(root), id, 4096, 4);
            QueuedBatch? pending = await reopened.PeekAsync(CancellationToken.None);
            Assert.IsNotNull(pending);
            Assert.AreEqual(batch.BatchId, pending.BatchId);
            Assert.AreSequenceEqual(batch.Payload, pending.Payload);
            Assert.IsTrue(await reopened.AcknowledgeAsync(batch.BatchId, CancellationToken.None));
            Assert.IsNull(await reopened.PeekAsync(CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
