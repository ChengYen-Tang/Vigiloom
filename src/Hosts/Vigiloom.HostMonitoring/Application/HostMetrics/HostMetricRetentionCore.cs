using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

internal static class HostMetricRetentionCore
{
    internal const int BatchSize = 500;
    internal static async Task<(int Samples, int Rollups)?> RunBatchAsync(DbContext db, CancellationToken token)
    {
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx.GetDbTransaction();
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = N'Vigiloom.HostMetricRollupBackfill',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 1000;
            IF @result = -1
            BEGIN
                SELECT CAST(NULL AS int), CAST(NULL AS int);
                RETURN;
            END;
            IF @result < 0 THROW 51000, 'Host metric maintenance lock could not be acquired.', 1;

            DECLARE @cutoff datetimeoffset(7) = DATEADD(hour, -@hours, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'));
            WITH expired AS (
                SELECT TOP (@batchSize) * FROM [agent].[HostMetrics]
                WHERE [OccurredAt] < @cutoff ORDER BY [OccurredAt], [RowId]
            )
            DELETE FROM expired;
            DECLARE @samples int = @@ROWCOUNT;
            WITH expired AS (
                SELECT TOP (@batchSize) * FROM [agent].[VmSamples]
                WHERE [At] < @cutoff ORDER BY [At], [RowId]
            )
            DELETE FROM expired;
            SET @samples += @@ROWCOUNT;

            -- The history query uses retained raw samples for a bucket crossing the cutoff.
            WITH expired AS (
                SELECT TOP (@batchSize) * FROM [agent].[HostMetricRollups]
                WHERE [WindowStart] < @cutoff ORDER BY [WindowStart], [RowId]
            )
            DELETE FROM expired;
            SELECT @samples, @@ROWCOUNT;
            """;
        command.Parameters.Add(new SqlParameter("@hours", SqlDbType.Int) { Value = HostMetricRetention.Hours });
        command.Parameters.Add(new SqlParameter("@batchSize", SqlDbType.Int) { Value = BatchSize });
        (int Samples, int Rollups) removed;
        await using (DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, token))
        {
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("SQL retention did not report its batch counts.");
            // A timeout leaves work for this run to retry.
            if (reader.IsDBNull(0)) return null;
            removed = (reader.GetInt32(0), reader.GetInt32(1));
        }
        await tx.CommitAsync(token);
        return removed;
    }
}
