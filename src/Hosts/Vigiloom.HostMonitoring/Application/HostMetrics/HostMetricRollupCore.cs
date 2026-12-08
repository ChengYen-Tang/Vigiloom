using System.Text;
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

internal static class HostMetricRollupCore
{
    internal static async Task<int> RunBatchAsync(DbContext db, CancellationToken token)
    {
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx.GetDbTransaction();
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.HostMetricRollupBackfill',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result;
            """;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(token)) < 0) return 0;
        HostMetric[] points = await db.Set<HostMetric>().FromSqlRaw("""
            SELECT TOP (100) * FROM [agent].[HostMetrics] WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
            WHERE [Aggregated] = 0 ORDER BY [RowId]
            """).ToArrayAsync(token);
        IGrouping<(Guid AgentId, Contracts.Agent.AgentMetricKind Kind, string Source, string? Dimension, DateTimeOffset Start), HostMetric>[] groups = points.GroupBy(point => (point.AgentId, point.Kind, point.Source, point.Dimension, Start: WindowStart(point.OccurredAt))).ToArray();
        if (groups.Length == 0) return 0;
        StringBuilder sql = new("SELECT * FROM [agent].[HostMetricRollups] WHERE ");
        List<object> parameters = new(groups.Length * 5);
        for (int i = 0; i < groups.Length; i++)
        {
            if (i > 0) sql.Append(" OR ");
            (Guid AgentId, Contracts.Agent.AgentMetricKind Kind, string Source, string? Dimension, DateTimeOffset Start) key = groups[i].Key;
            sql.Append($"([AgentId] = @agent{i} AND [Kind] = @kind{i} AND [WindowStart] = @start{i} AND [SourceBytes] = @source{i} AND ");
            parameters.Add(new SqlParameter($"@agent{i}", SqlDbType.UniqueIdentifier) { Value = key.AgentId });
            parameters.Add(new SqlParameter($"@kind{i}", SqlDbType.Int) { Value = (int)key.Kind });
            parameters.Add(new SqlParameter($"@start{i}", SqlDbType.DateTimeOffset) { Value = key.Start });
            parameters.Add(new SqlParameter($"@source{i}", SqlDbType.VarBinary, 256) { Value = Encoding.Unicode.GetBytes(key.Source) });
            if (key.Dimension is null) sql.Append("[DimensionBytes] IS NULL)");
            else
            {
                sql.Append($"[DimensionBytes] = @dimension{i})");
                parameters.Add(new SqlParameter($"@dimension{i}", SqlDbType.VarBinary, 512) { Value = Encoding.Unicode.GetBytes(key.Dimension) });
            }
        }
        // The transaction-owned application lock serializes all rollup writers.
        Dictionary<(Guid AgentId, Contracts.Agent.AgentMetricKind Kind, string Source, string? Dimension, DateTimeOffset Start), HostMetricRollup>? existing = (await db.Set<HostMetricRollup>().FromSqlRaw(sql.ToString(), parameters.ToArray()).ToArrayAsync(token))
            .ToDictionary(x => (x.AgentId, x.Kind, x.Source, x.Dimension, Start: x.WindowStart));
        foreach (IGrouping<(Guid AgentId, Contracts.Agent.AgentMetricKind Kind, string Source, string? Dimension, DateTimeOffset Start), HostMetric>? group in groups)
        {
            if (!existing.TryGetValue(group.Key, out HostMetricRollup? bucket))
            {
                bucket = new HostMetricRollup(group.First(), group.Key.Start);
                db.Set<HostMetricRollup>().Add(bucket);
            }
            foreach (HostMetric? point in group) bucket.Add(point);
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return points.Length;
    }


    private static DateTimeOffset WindowStart(DateTimeOffset value)
    {
        long ticks = value.ToUniversalTime().Ticks;
        return new(ticks - ticks % TimeSpan.FromMinutes(5).Ticks, TimeSpan.Zero);
    }
}
