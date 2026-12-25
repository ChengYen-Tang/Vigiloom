using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

internal static class HostMetricRollupCore
{
    internal const int BatchSize = 500;

    internal static async Task<int?> RunBatchAsync(DbContext db, CancellationToken token)
    {
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
        command.Parameters.Add(new SqlParameter("@batchSize", SqlDbType.Int) { Value = BatchSize });
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @lock int;
            EXEC @lock = sys.sp_getapplock @Resource = N'Vigiloom.HostMetricRollupBackfill',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 1000;
            IF @lock = -1
            BEGIN
                SELECT CAST(NULL AS int);
                RETURN;
            END;
            IF @lock < 0 THROW 51000, 'Host metric maintenance lock could not be acquired.', 1;

            DECLARE @points TABLE (
                AgentId uniqueidentifier NOT NULL, Kind int NOT NULL, [Source] varbinary(256) NOT NULL,
                Dimension varbinary(512) NULL, OccurredAt datetimeoffset(7) NOT NULL, [Value] float NOT NULL
            );
            -- The clustered RowId scan revisits the entire processed prefix for every batch.
            WITH pending AS (
                SELECT TOP (@batchSize) * FROM [agent].[HostMetrics]
                    WITH (INDEX(IX_HostMetrics_Unaggregated), UPDLOCK, READPAST, READCOMMITTEDLOCK)
                WHERE Aggregated = 0 ORDER BY RowId
            )
            UPDATE pending SET Aggregated = 1
            OUTPUT inserted.AgentId, inserted.Kind, CONVERT(varbinary(256), inserted.Source),
                CONVERT(varbinary(512), inserted.Dimension), inserted.OccurredAt, inserted.[Value] INTO @points;
            DECLARE @processed int = @@ROWCOUNT;

            IF @processed > 0
            BEGIN
                DECLARE @buckets TABLE (
                    AgentId uniqueidentifier NOT NULL, Kind int NOT NULL, [Source] varbinary(256) NOT NULL,
                    Dimension varbinary(512) NULL, WindowStart datetimeoffset(7) NOT NULL, LastOccurredAt datetimeoffset(7) NOT NULL,
                    [Count] bigint NOT NULL, Minimum float NOT NULL, Maximum float NOT NULL, [Sum] float NOT NULL
                );
                INSERT @buckets
                SELECT point.AgentId, point.Kind, point.Source, point.Dimension, bucket.StartAt, MAX(point.OccurredAt),
                    COUNT_BIG(*), MIN(point.[Value]), MAX(point.[Value]), SUM(point.[Value])
                FROM @points AS point
                CROSS APPLY (VALUES (SWITCHOFFSET(point.OccurredAt, '+00:00'))) utc(OccurredAt)
                CROSS APPLY (VALUES (DATETIMEOFFSETFROMPARTS(
                    YEAR(utc.OccurredAt), MONTH(utc.OccurredAt), DAY(utc.OccurredAt),
                    DATEPART(hour, utc.OccurredAt), DATEPART(minute, utc.OccurredAt) / 5 * 5, 0, 0, 0, 0, 7
                ))) bucket(StartAt)
                GROUP BY point.AgentId, point.Kind, point.Source, point.Dimension, bucket.StartAt;

                UPDATE rollup SET
                    LastOccurredAt = CASE WHEN bucket.LastOccurredAt > rollup.LastOccurredAt THEN bucket.LastOccurredAt ELSE rollup.LastOccurredAt END,
                    [Count] = rollup.[Count] + bucket.[Count],
                    Minimum = CASE WHEN bucket.Minimum < rollup.Minimum THEN bucket.Minimum ELSE rollup.Minimum END,
                    Maximum = CASE WHEN bucket.Maximum > rollup.Maximum THEN bucket.Maximum ELSE rollup.Maximum END,
                    [Sum] = rollup.[Sum] + bucket.[Sum]
                FROM @buckets bucket
                INNER JOIN [agent].[HostMetricRollups] rollup
                    ON rollup.AgentId = bucket.AgentId AND rollup.Kind = bucket.Kind
                    AND rollup.WindowStart = bucket.WindowStart AND rollup.SourceBytes = bucket.Source
                    AND (rollup.DimensionBytes = bucket.Dimension OR (rollup.DimensionBytes IS NULL AND bucket.Dimension IS NULL));

                INSERT [agent].[HostMetricRollups] (AgentId, Kind, [Source], Dimension, WindowStart, LastOccurredAt, [Count], Minimum, Maximum, [Sum])
                SELECT bucket.AgentId, bucket.Kind, CONVERT(nvarchar(128), bucket.Source), CONVERT(nvarchar(256), bucket.Dimension),
                    bucket.WindowStart, bucket.LastOccurredAt, bucket.[Count], bucket.Minimum, bucket.Maximum, bucket.[Sum]
                FROM @buckets bucket
                WHERE NOT EXISTS (
                    SELECT 1 FROM [agent].[HostMetricRollups] rollup
                    WHERE rollup.AgentId = bucket.AgentId AND rollup.Kind = bucket.Kind
                        AND rollup.WindowStart = bucket.WindowStart AND rollup.SourceBytes = bucket.Source
                        AND (rollup.DimensionBytes = bucket.Dimension OR (rollup.DimensionBytes IS NULL AND bucket.Dimension IS NULL))
                );
            END;
            SELECT @processed;
            """;
        object? result = await command.ExecuteScalarAsync(token);
        if (result is DBNull) return null;
        if (result is not int processed) throw new InvalidOperationException("SQL rollup did not report its batch count.");
        await transaction.CommitAsync(token);
        return processed;
    }
}
