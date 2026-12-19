using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

internal static class HostMetricInserter
{
    private static readonly SqlMetaData[] Columns =
    [
        new("MessageId", SqlDbType.UniqueIdentifier),
        new("Ordinal", SqlDbType.Int),
        new("OccurredAt", SqlDbType.DateTimeOffset, 0, 7),
        new("Kind", SqlDbType.Int),
        new("Source", SqlDbType.NVarChar, 128),
        new("Dimension", SqlDbType.NVarChar, 256),
        new("Value", SqlDbType.Float)
    ];

    internal static async Task WriteAsync(HostMonitoringDbContext db, Guid agentId, Guid batchId, DateTimeOffset receivedAt,
        IReadOnlyList<AgentMetricPoint> points, HashSet<Guid> duplicates, CancellationToken token)
    {
        if (points.Count == duplicates.Count) return;

        SqlParameter rows = new("@points", SqlDbType.Structured)
        {
            TypeName = "agent.HostMetricPoints",
            Value = Rows(points, duplicates, token)
        };
        await db.Database.ExecuteSqlAsync($"""
            INSERT [agent].[HostMetrics]
                ([AgentId], [BatchId], [MessageId], [Ordinal], [OccurredAt], [ReceivedAt], [Kind], [Source], [Dimension], [Value], [Aggregated])
            SELECT {agentId}, {batchId}, [MessageId], [Ordinal], [OccurredAt], {receivedAt.ToUniversalTime()},
                [Kind], [Source], [Dimension], [Value], 0
            FROM {rows} ORDER BY [Ordinal]
            """, token);
    }

    private static IEnumerable<SqlDataRecord> Rows(IReadOnlyList<AgentMetricPoint> points, HashSet<Guid> duplicates, CancellationToken token)
    {
        // SqlClient consumes each record before advancing, so only one row buffer is needed.
        SqlDataRecord row = new(Columns);
        for (int ordinal = 0; ordinal < points.Count; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            AgentMetricPoint point = points[ordinal];
            if (duplicates.Contains(point.MessageId)) continue;
            row.SetGuid(0, point.MessageId);
            row.SetInt32(1, ordinal);
            row.SetDateTimeOffset(2, point.OccurredAt);
            row.SetInt32(3, (int)point.Kind);
            row.SetString(4, point.Source);
            if (point.Dimension is null) row.SetDBNull(5);
            else row.SetString(5, point.Dimension);
            row.SetDouble(6, point.Value);
            yield return row;
        }
    }
}
