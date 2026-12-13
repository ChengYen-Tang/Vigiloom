using System.Text;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class DurableBatchQueueTests
{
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
