using System.Data;
using System.Data.Common;

using Vigiloom.Infrastructure.LogAdmission;

namespace Vigiloom.Operations.LogAdmission;

public enum LogSourceKind : byte { Agent = 1, Application = 2 }
public readonly record struct LogSource(LogSourceKind Kind, Guid Id);

/// <summary>Atomically admits a count of logs into the shared central and authenticated source budgets.</summary>
public static class LogAdmission
{

    /// <remarks>
    /// The source must be derived from authentication, and the caller must revalidate authorization
    /// and deduplication before this call. Keep the same transaction through data persistence and
    /// commit. Call once per transaction, for one source. Never acknowledge an uncommitted write.
    /// </remarks>
    public static async Task<LogAdmissionResult> AdmitAsync(DbConnection connection, DbTransaction transaction,
        LogSource source, int count, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (connection.State != ConnectionState.Open || !ReferenceEquals(transaction.Connection, connection))
            throw new InvalidOperationException("An open connection and its active transaction are required.");
        if (source.Kind is not (LogSourceKind.Agent or LogSourceKind.Application) || source.Id.Version != 7 || count <= 0)
            throw new ArgumentException("A trusted source and positive record count are required.");

        // Run the read, refill and debit together so the shared lock never waits for a
        // client-side read/modify/write round trip. The caller still owns commit and rollback.
        LogQuotaValues defaults = LogQuotaValues.Default;
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = AdmitSql;
        Add(command, "@global", DbType.Guid, Guid.Empty);
        Add(command, "@kind", DbType.Byte, (byte)source.Kind);
        Add(command, "@source", DbType.Guid, source.Id);
        Add(command, "@count", DbType.Int32, count);
        Add(command, "@unit", DbType.Int64, TokenBucket.Unit);
        Add(command, "@defaultSourceRate", DbType.Int32, defaults.SourceRate);
        Add(command, "@defaultSourceBurst", DbType.Int32, defaults.SourceBurst);
        Add(command, "@defaultGlobalRate", DbType.Int32, defaults.GlobalRate);
        Add(command, "@defaultGlobalBurst", DbType.Int32, defaults.GlobalBurst);
        long result = (long)(await command.ExecuteScalarAsync(token)
            ?? throw new InvalidOperationException("Log admission did not return a result."));
        return result switch
        {
            -2 => new(LogAdmissionStatus.BatchTooLarge),
            -1 => new(LogAdmissionStatus.Busy),
            0 => new(LogAdmissionStatus.Accepted),
            _ => new(LogAdmissionStatus.RateLimited, TimeSpan.FromTicks(result * 10))
        };
    }

    private static void Add(DbCommand command, string name, DbType type, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    // Returns a positive retry delay in microseconds, zero for admission, or a negative rejection code.
    private const string AdmitSql = """
        SET NOCOUNT ON;
        DECLARE @minTime datetimeoffset(7) = '0001-01-01T00:00:00+00:00', @globalKind tinyint = 0;
        DECLARE @sourceRate int = @defaultSourceRate, @sourceBurst int = @defaultSourceBurst,
                @globalRate int = @defaultGlobalRate, @globalBurst int = @defaultGlobalBurst,
                @version varbinary(8) = 0x, @updatedAt datetimeoffset(7) = @minTime;
        SELECT @sourceRate = [SourceRate], @sourceBurst = [SourceBurst], @globalRate = [GlobalRate], @globalBurst = [GlobalBurst],
               @version = [Version], @updatedAt = [UpdatedAt]
        FROM [logquota].[Policies] WITH (HOLDLOCK) WHERE [Name] = N'central';
        IF @count > @sourceBurst OR @count > @globalBurst
        BEGIN
            SELECT CAST(-2 AS bigint);
            RETURN;
        END;

        DECLARE @lockResult int;
        EXEC @lockResult = sys.sp_getapplock @Resource = N'Vigiloom.LogAdmission', @LockMode = 'Exclusive',
             @LockOwner = 'Transaction', @LockTimeout = 5000;
        IF @lockResult < 0
        BEGIN
            SELECT CAST(-1 AS bigint);
            RETURN;
        END;

        DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'),
                @needed bigint = @count * @unit;
        DECLARE @globalTokens bigint, @sourceTokens bigint, @globalLast datetimeoffset(7), @sourceLast datetimeoffset(7),
                @retry bigint;
        -- Keep refill and retry arithmetic aligned with TokenBucket, including the
        -- elapsed floor and future wait ceiling at sub-microsecond boundaries.
        SELECT @globalTokens = MAX(CASE WHEN limits.Kind = @globalKind THEN refill.Tokens ELSE 0 END),
               @sourceTokens = MAX(CASE WHEN limits.Kind = @kind THEN refill.Tokens ELSE 0 END),
               @globalLast = MAX(CASE WHEN limits.Kind = @globalKind THEN refill.LastRefill ELSE @minTime END),
               @sourceLast = MAX(CASE WHEN limits.Kind = @kind THEN refill.LastRefill ELSE @minTime END),
               @retry = MAX(CASE WHEN refill.Tokens >= @needed THEN 0
                                 ELSE (@needed - refill.Tokens + limits.Rate - 1) / limits.Rate + elapsed.FutureWait END)
        FROM (VALUES (@globalKind, @global, @globalBurst * @unit, @globalRate),
                     (@kind, @source, @sourceBurst * @unit, @sourceRate)) limits(Kind, SourceId, Capacity, Rate)
        LEFT JOIN [logquota].[Buckets] AS bucket ON bucket.Kind = limits.Kind AND bucket.SourceId = limits.SourceId
        CROSS APPLY (VALUES (
            CASE WHEN bucket.PolicyVersion <> @version AND @updatedAt > bucket.LastRefill
                 THEN @updatedAt ELSE COALESCE(bucket.LastRefill, @now) END,
            CASE WHEN bucket.Microtokens < limits.Capacity THEN bucket.Microtokens ELSE limits.Capacity END
        )) currentState(LastRefill, Tokens)
        CROSS APPLY (VALUES (
            CASE WHEN @now > currentState.LastRefill THEN DATEDIFF_BIG(microsecond, currentState.LastRefill, @now)
                 - CASE WHEN DATEPART(nanosecond, @now) % 1000 < DATEPART(nanosecond, currentState.LastRefill) % 1000 THEN 1 ELSE 0 END
                 ELSE 0 END,
            CASE WHEN @now < currentState.LastRefill THEN DATEDIFF_BIG(microsecond, @now, currentState.LastRefill)
                 + CASE WHEN DATEPART(nanosecond, @now) % 1000 < DATEPART(nanosecond, currentState.LastRefill) % 1000 THEN 1 ELSE 0 END
                 ELSE 0 END
        )) elapsed(RefillTime, FutureWait)
        CROSS APPLY (VALUES (
            CASE WHEN elapsed.RefillTime >= (limits.Capacity - currentState.Tokens + limits.Rate - 1) / limits.Rate
                 THEN limits.Capacity ELSE currentState.Tokens + elapsed.RefillTime * limits.Rate END,
            CASE WHEN @now > currentState.LastRefill THEN @now ELSE currentState.LastRefill END
        )) refill(Tokens, LastRefill);

        IF @retry > 0
        BEGIN
            SELECT @retry;
            RETURN;
        END;

        UPDATE bucket SET [Microtokens] = debit.Tokens - @needed, [LastRefill] = debit.LastRefill, [PolicyVersion] = @version
        FROM [logquota].[Buckets] AS bucket
        JOIN (VALUES (@globalKind, @global, @globalTokens, @globalLast),
                     (@kind, @source, @sourceTokens, @sourceLast)) debit(Kind, SourceId, Tokens, LastRefill)
            ON bucket.Kind = debit.Kind AND bucket.SourceId = debit.SourceId;
        IF @@ROWCOUNT < 2
            INSERT INTO [logquota].[Buckets] ([Kind], [SourceId], [Microtokens], [LastRefill], [PolicyVersion])
            SELECT debit.Kind, debit.SourceId, debit.Tokens - @needed, debit.LastRefill, @version
            FROM (VALUES (@globalKind, @global, @globalTokens, @globalLast),
                         (@kind, @source, @sourceTokens, @sourceLast)) debit(Kind, SourceId, Tokens, LastRefill)
            WHERE NOT EXISTS (SELECT 1 FROM [logquota].[Buckets] AS bucket
                              WHERE bucket.Kind = debit.Kind AND bucket.SourceId = debit.SourceId);
        SELECT CAST(0 AS bigint);
        """;
}
