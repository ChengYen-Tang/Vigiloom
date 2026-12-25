using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Logs;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class LogCursorTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InitializesOnlyMissingCursorAndKeepsItAfterSettingsChange(bool previouslyBound)
    {
        CancellationToken token = context.CancellationToken;
        string root = Path.Combine(AppContext.BaseDirectory, $"logs-{Guid.CreateVersion7():N}");
        try
        {
            IdentityVault vault = new(root);
            Guid id = Guid.CreateVersion7();
            const string server = "https://localhost/";
            await using (IdentityVault.Session session = vault.Acquire())
                await session.WriteAsync(new IdentityState { AgentId = id, Server = server, MachineSecret = Convert.ToBase64String(new byte[32]).TrimEnd('=') }, token);
            AgentSettingsOwner owner = new(id, server, vault.StateDirectory);
            DurableBatchQueue queue = new(vault, id);
            AgentLogSourceSetting source = new(Guid.CreateVersion7(), Guid.CreateVersion7(), AgentLogSourceKind.Journal,
                "journal", "local", true, 1, null);
            if (previouslyBound)
                Assert.IsTrue(await queue.BindLogSourceAsync(owner, source.SourceId, null, source.Generation, false, token));
            TailReader reader = new();
            LogCollectionCycle cycle = new(owner, queue, TimeProvider.System, _ => reader);
            await cycle.RunAsync(AgentLogSettingsSnapshot.Create([source]), Guid.CreateVersion7(), () => true, token);
            Assert.AreEqual("ptail", reader.Position);
            Assert.IsFalse(await queue.BindLogSourceAsync(owner, source.SourceId, source.Generation, source.Generation, false, token, "pother"));
            AgentLogSourceSetting renamed = source with { Name = "renamed", Generation = Guid.CreateVersion7() };
            await cycle.RunAsync(AgentLogSettingsSnapshot.Create([renamed]), Guid.CreateVersion7(), () => true, token);
            Assert.AreEqual(1, reader.Initializations);
            Assert.AreEqual(new LogCursor(renamed.Generation, "ptail"), await queue.ReadLogCursorAsync(owner, source.SourceId, token));
            Guid resetGeneration = Guid.CreateVersion7();
            Assert.IsTrue(await queue.BindLogSourceAsync(owner, source.SourceId, renamed.Generation, resetGeneration, true, token));
            Assert.IsTrue(await queue.BindLogSourceAsync(owner, source.SourceId, resetGeneration, renamed.Generation, false, token, "pupdated"));
            IReadOnlyList<LogSourceCycleResult> next = await cycle.RunAsync(AgentLogSettingsSnapshot.Create([renamed]),
                Guid.CreateVersion7(), () => true, token);
            Assert.AreEqual(LogSourceCycleStatus.End, next.Single().Status);
            Assert.AreEqual("pupdated", reader.Position);
            Assert.AreEqual(1, reader.Initializations);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task NativeBatchCommitsOnlyAcceptedRecordsAndReplaysAfterQueueFull()
    {
        CancellationToken token = context.CancellationToken;
        string root = Path.Combine(AppContext.BaseDirectory, $"logs-{Guid.CreateVersion7():N}");
        try
        {
            IdentityVault vault = new(root);
            Guid id = Guid.CreateVersion7();
            const string server = "https://localhost/";
            await using (IdentityVault.Session session = vault.Acquire())
                await session.WriteAsync(new IdentityState { AgentId = id, Server = server, MachineSecret = Convert.ToBase64String(new byte[32]).TrimEnd('=') }, token);
            AgentSettingsOwner owner = new(id, server, vault.StateDirectory);
            DurableBatchQueue queue = new(vault, id, maximumBatches: 1);
            LogSource source = new(Guid.CreateVersion7(), Guid.CreateVersion7(), AgentLogSourceKind.Journal, "journal", 1);
            Assert.IsTrue(await queue.BindLogSourceAsync(owner, source.Id, null, source.Generation, false, token, "0"));
            LogCollector collector = new(queue, TimeProvider.System);
            NativeReader reader = new();
            LogCollectBatchResult first = await collector.CollectBatchAsync(owner, source, reader, 10, () => true, null, token);
            Assert.AreEqual(new LogCollectBatchResult(LogCollectStatus.Queued, 2, true), first);
            Assert.AreEqual(3, reader.ReadCount);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                LogCollectBatchResult full = await collector.CollectBatchAsync(owner, source, reader, 1, () => true, null, token);
                Assert.AreEqual(LogCollectStatus.Full, full.Status);
                Assert.AreEqual("2", reader.Start);
                Assert.AreEqual(new LogCursor(source.Generation, "2"), await queue.ReadLogCursorAsync(owner, source.Id, token));
            }
            Assert.AreEqual(5, reader.ReadCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class NativeReader : INativeLogSourceReader
    {
        public string? Start { get; private set; }
        public int ReadCount { get; private set; }
        public ValueTask<LogReadResult> ReadAsync(string? cursor, CancellationToken token) => throw new NotSupportedException();

        public void ReadBatch(string? cursor, Func<LogReadResult, bool> accept, CancellationToken token)
        {
            Start = cursor;
            string content = new('a', AgentLogBatchCodec.MaximumContentCharacters);
            for (int index = int.Parse(cursor!, System.Globalization.CultureInfo.InvariantCulture) + 1; index <= 5; index++)
            {
                ReadCount++;
                if (!accept(new(LogReadStatus.Record, index.ToString(System.Globalization.CultureInfo.InvariantCulture), new(null, content)))) return;
            }
        }
    }

    private sealed class TailReader : ILogSourceReader
    {
        public int Initializations { get; private set; }
        public string? Position { get; private set; }

        public string InitialCursor(CancellationToken token)
        {
            Initializations++;
            return "ptail";
        }

        public ValueTask<LogReadResult> ReadAsync(string? cursor, CancellationToken token)
        {
            Position = cursor;
            return ValueTask.FromResult(new LogReadResult(LogReadStatus.End));
        }
    }
}
