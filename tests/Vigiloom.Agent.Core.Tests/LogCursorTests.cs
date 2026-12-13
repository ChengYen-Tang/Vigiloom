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
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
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
