using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Logs;
using Vigiloom.Agent.Platforms.Windows.Logs;

namespace Vigiloom.Agent.Platforms.Windows.Tests;

[TestClass]
public sealed class EventBookmarkTests(TestContext context)
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task NewSourceCanResumeFromTheLatestSystemEvent()
    {
        WindowsEventLogReader reader = new("System");
        string? bookmark = reader.InitialCursor(context.CancellationToken);
        Assert.IsNotNull(bookmark);
        LogReadResult next = await reader.ReadAsync(bookmark, context.CancellationToken);
        Assert.AreNotEqual(LogReadStatus.Gap, next.Status);
        if (next.Status == LogReadStatus.Record) Assert.AreNotEqual(bookmark, next.NextCursor);
    }
}
