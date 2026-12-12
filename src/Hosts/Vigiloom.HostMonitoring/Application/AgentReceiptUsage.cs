using Microsoft.EntityFrameworkCore;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Count retained receipts and their original wire lengths for one Agent.</summary>
internal static class AgentReceiptUsage
{
    public static async Task<(long Count, long Bytes)> ReadAsync(DbContext db, Guid agentId, CancellationToken token)
    {
        // A clustered scan can wait on writes from other Agents despite the per-Agent lock.
        ReceiptUsage usage = await db.Database.SqlQuery<ReceiptUsage>($"""
            SELECT COUNT_BIG(*) AS [Count], COALESCE(SUM(CONVERT(bigint, [ByteCount])), CONVERT(bigint, 0)) AS [Bytes]
            FROM [agent].[ReceivedBatches] WITH (FORCESEEK, INDEX(IX_ReceivedBatches_AgentId_BatchId))
            WHERE [AgentId] = {agentId}
            """).SingleAsync(token);
        return (usage.Count, usage.Bytes);
    }

    private sealed record ReceiptUsage(long Count, long Bytes);
}
