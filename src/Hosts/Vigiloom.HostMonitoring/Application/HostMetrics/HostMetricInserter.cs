using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

internal static class HostMetricInserter
{
    private const int RowsPerCommand = 64;

    private const string InsertSql = """
        INSERT INTO [agent].[HostMetrics]
            ([AgentId], [BatchId], [MessageId], [Ordinal], [OccurredAt], [ReceivedAt], [Kind], [Source], [Dimension], [Value], [Aggregated])
        VALUES
        """;

    internal static async Task WriteAsync(HostMonitoringDbContext db, Guid agentId, Guid batchId, DateTimeOffset receivedAt,
        IReadOnlyList<AgentMetricPoint> points, HashSet<Guid> duplicates, CancellationToken token)
    {
        await using DbBatch batch = db.Database.GetDbConnection().CreateBatch();
        batch.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        batch.Timeout = db.Database.GetCommandTimeout() ?? 30;

        for (int offset = 0; offset < points.Count; offset += RowsPerCommand)
        {
            token.ThrowIfCancellationRequested();
            DbBatchCommand insert = batch.CreateBatchCommand();
            StringBuilder sql = new(InsertSql);
            int end = Math.Min(offset + RowsPerCommand, points.Count);
            int rows = 0;
            for (int ordinal = offset; ordinal < end; ordinal++)
            {
                AgentMetricPoint point = points[ordinal];
                if (duplicates.Contains(point.MessageId)) continue;

                if (rows != 0) sql.Append(',');
                string suffix = rows.ToString(CultureInfo.InvariantCulture);
                sql.Append($"(@agent,@batch,@message{suffix},@ordinal{suffix},@occurred{suffix},@received,@kind{suffix},@source{suffix},@dimension{suffix},@value{suffix},0)");
                insert.Parameters.Add(new SqlParameter("@message" + suffix, SqlDbType.UniqueIdentifier) { Value = point.MessageId });
                insert.Parameters.Add(new SqlParameter("@ordinal" + suffix, SqlDbType.Int) { Value = ordinal });
                insert.Parameters.Add(new SqlParameter("@occurred" + suffix, SqlDbType.DateTimeOffset) { Scale = 7, Value = point.OccurredAt });
                insert.Parameters.Add(new SqlParameter("@kind" + suffix, SqlDbType.Int) { Value = (int)point.Kind });
                insert.Parameters.Add(new SqlParameter("@source" + suffix, SqlDbType.NVarChar, 128) { Value = point.Source });
                insert.Parameters.Add(new SqlParameter("@dimension" + suffix, SqlDbType.NVarChar, 256) { Value = (object?)point.Dimension ?? DBNull.Value });
                insert.Parameters.Add(new SqlParameter("@value" + suffix, SqlDbType.Float) { Value = point.Value });
                rows++;
            }

            if (rows == 0) continue;
            insert.Parameters.Add(new SqlParameter("@agent", SqlDbType.UniqueIdentifier) { Value = agentId });
            insert.Parameters.Add(new SqlParameter("@batch", SqlDbType.UniqueIdentifier) { Value = batchId });
            insert.Parameters.Add(new SqlParameter("@received", SqlDbType.DateTimeOffset) { Scale = 7, Value = receivedAt.ToUniversalTime() });
            insert.CommandText = sql.ToString();
            batch.BatchCommands.Add(insert);
        }

        if (batch.BatchCommands.Count != 0) await batch.ExecuteNonQueryAsync(token);
    }
}
