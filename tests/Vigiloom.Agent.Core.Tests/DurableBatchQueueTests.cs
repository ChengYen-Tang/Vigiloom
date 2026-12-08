using System.Text;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class DurableBatchQueueTests
{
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
            CollectionAssert.AreEqual(batch.Payload, pending.Payload);
            Assert.IsTrue(await reopened.AcknowledgeAsync(batch.BatchId, CancellationToken.None));
            Assert.IsNull(await reopened.PeekAsync(CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
