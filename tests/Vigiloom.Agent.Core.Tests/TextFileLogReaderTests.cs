using Vigiloom.Agent.Core.Logs;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class TextFileLogReaderTests(TestContext context)
{
    [TestMethod]
    [DataRow(4094)]
    [DataRow(4095)]
    [DataRow(4096)]
    [DataRow(8192)]
    public async Task ShortReadPreservesTheExactRecordAndResumePosition(int length)
    {
        CancellationToken token = context.CancellationToken;
        string path = Path.Combine(AppContext.BaseDirectory, $"agent-log-{Guid.CreateVersion7():N}.log");
        TextFileLogReader reader = new(path, AgentTextLogMode.SingleLine, TimeProvider.System);
        try
        {
            string line = new string('a', length) + "\n";
            await File.WriteAllTextAsync(path, "first\n" + line + "last\n", token);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
            LogReadResult first = await reader.ReadAsync(null, token);
            Assert.IsNotNull(first.NextCursor);
            LogReadResult next = await reader.ReadAsync(first.NextCursor, token);
            Assert.AreEqual(line, next.Record?.Content);
            Assert.IsNotNull(next.NextCursor);
            Assert.AreEqual("last\n", (await reader.ReadAsync(next.NextCursor, token)).Record?.Content);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task ResumeReadsOnlyAppendedTextAndDetectsTruncation()
    {
        CancellationToken token = context.CancellationToken;
        string path = Path.Combine(AppContext.BaseDirectory, $"agent-log-{Guid.CreateVersion7():N}.log");
        TextFileLogReader reader = new(path, AgentTextLogMode.SingleLine, TimeProvider.System);
        try
        {
            await File.WriteAllTextAsync(path, "before update\n", token);
            LogReadResult first = await reader.ReadAsync(null, token);
            Assert.AreEqual(LogReadStatus.Record, first.Status);
            Assert.AreEqual("before update\n", first.Record?.Content);
            Assert.IsNotNull(first.NextCursor);
            Assert.AreEqual(LogReadStatus.End, (await reader.ReadAsync(first.NextCursor, token)).Status);

            await File.AppendAllTextAsync(path, "after update\n", token);
            LogReadResult next = await reader.ReadAsync(first.NextCursor, token);
            Assert.AreEqual(LogReadStatus.Record, next.Status);
            Assert.AreEqual("after update\n", next.Record?.Content);
            Assert.IsNotNull(next.NextCursor);

            await File.WriteAllTextAsync(path, "rewritten\n", token);
            LogReadResult rewritten = await reader.ReadAsync(next.NextCursor, token);
            Assert.AreEqual(LogReadStatus.Gap, rewritten.Status);
            Assert.AreEqual(AgentLogGapReason.CursorLost, rewritten.Gap?.Reason);
        }
        finally { File.Delete(path); }
    }
}
