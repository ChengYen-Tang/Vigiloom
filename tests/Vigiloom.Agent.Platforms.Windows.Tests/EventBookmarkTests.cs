using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Logs;
using Vigiloom.Agent.Platforms.Windows.Logs;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Platforms.Windows.Tests;

[TestClass]
public sealed class EventBookmarkTests(TestContext context)
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task CancellationInsideBatchAllowsResumeFromLastAcceptedBookmark()
    {
        WindowsEventLogReader reader = new("System");
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        string? position = null;
        LogReadResult? first = null;
        reader.ReadBatch(null, item => { first = item; return false; }, context.CancellationToken);
        Assert.IsNotNull(first);
        if (first.Status == LogReadStatus.End) return;
        Assert.ThrowsExactly<OperationCanceledException>(() => reader.ReadBatch(null, item =>
        {
            position = item.NextCursor;
            stop.Cancel();
            return true;
        }, stop.Token));
        Assert.IsNotNull(position);
        LogReadResult next = await reader.ReadAsync(position, context.CancellationToken);
        Assert.AreNotEqual(position, next.NextCursor);
        Assert.AreNotEqual(AgentLogGapReason.CursorLost, next.Gap?.Reason);
    }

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
