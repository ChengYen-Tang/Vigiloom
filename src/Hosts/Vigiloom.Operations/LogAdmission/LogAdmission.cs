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
    public static Task<LogAdmissionResult> AdmitAsync(DbConnection connection, DbTransaction transaction,
        LogSource source, int count, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (connection.State != ConnectionState.Open || !ReferenceEquals(transaction.Connection, connection))
            throw new InvalidOperationException("An open connection and its active transaction are required.");
        return DebitAsync(connection, transaction, AdmitSql, source, count, token);
    }

    internal static Task<LogAdmissionResult> AdmitApplicationsAsync(DbConnection connection, DbTransaction transaction,
        Dictionary<Guid, int> charges, CancellationToken token)
    {
        if (charges.Count == 1)
        {
            (Guid id, int count) = charges.First();
            return AdmitAsync(connection, transaction, new(LogSourceKind.Application, id), count, token);
        }
        string json = System.Text.Json.JsonSerializer.Serialize(charges);
        return DebitAsync(connection, transaction, MultiSourceSql, new(LogSourceKind.Application, charges.First().Key),
            charges.Values.Sum(), token, json);
    }

    // A reservation writes only the buckets. Keep its transaction and commit in the same SQL command.
    internal static Task<LogAdmissionResult> ReserveAsync(DbConnection connection, Guid sourceId, int count, CancellationToken token) =>
        DebitAsync(connection, null, ReserveSql, new(LogSourceKind.Application, sourceId), count, token);

    private static async Task<LogAdmissionResult> DebitAsync(DbConnection connection, DbTransaction? transaction,
        string sql, LogSource source, int count, CancellationToken token, string? charges = null)
    {
        if (source.Kind is not (LogSourceKind.Agent or LogSourceKind.Application) || source.Id.Version != 7 || count <= 0)
            throw new ArgumentException("A trusted source and positive record count are required.");

        // Run the read, refill and debit together so the shared lock never waits for a
        // client-side read/modify/write round trip.
        LogQuotaValues defaults = LogQuotaValues.Default;
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Add(command, "@global", DbType.Guid, Guid.Empty);
        Add(command, "@kind", DbType.Byte, (byte)source.Kind);
        if (charges is null) Add(command, "@source", DbType.Guid, source.Id);
        else Add(command, "@charges", DbType.String, charges);
        Add(command, "@count", DbType.Int32, count);
        Add(command, "@unit", DbType.Int64, TokenBucket.Unit);
        Add(command, "@defaultSourceRate", DbType.Int32, defaults.SourceRate);
        Add(command, "@defaultSourceBurst", DbType.Int32, defaults.SourceBurst);
        Add(command, "@defaultGlobalRate", DbType.Int32, defaults.GlobalRate);
        Add(command, "@defaultGlobalBurst", DbType.Int32, defaults.GlobalBurst);
        return await TokenBucketSql.ExecuteDebitAsync(command, token);
    }

    private static void Add(DbCommand command, string name, DbType type, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private const string AdmitSql = DebitSql + "\nSELECT @debitResult;";

    private const string ReserveSql = """
        IF @@TRANCOUNT <> 0 THROW 51000, 'Log reservation requires an independent transaction.', 1;
        SET XACT_ABORT ON;
        BEGIN TRY
            BEGIN TRANSACTION;
        """ + "\n" + DebitSql + "\n" + """
            IF @debitResult = 0 COMMIT TRANSACTION;
            ELSE ROLLBACK TRANSACTION;
            SELECT @debitResult;
        END TRY
        BEGIN CATCH
            IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
            THROW;
        END CATCH;
        """;

    // Positive values are retry delays in microseconds, zero is admission, and negatives are rejection codes.
    private const string PolicySql = """
        SET NOCOUNT ON;
        DECLARE @debitResult bigint;
        DECLARE @minTime datetimeoffset(7) = '0001-01-01T00:00:00+00:00', @globalKind tinyint = 0;
        DECLARE @sourceRate int = @defaultSourceRate, @sourceBurst int = @defaultSourceBurst,
                @globalRate int = @defaultGlobalRate, @globalBurst int = @defaultGlobalBurst,
                @version varbinary(8) = 0x, @updatedAt datetimeoffset(7) = @minTime;
        SELECT @sourceRate = [SourceRate], @sourceBurst = [SourceBurst], @globalRate = [GlobalRate], @globalBurst = [GlobalBurst],
               @version = [Version], @updatedAt = [UpdatedAt]
        FROM [logquota].[Policies] WITH (HOLDLOCK) WHERE [Name] = N'central';
        """;

    private const string DebitSql = PolicySql + "\n" + """
        IF @count > @sourceBurst OR @count > @globalBurst
        BEGIN
            SET @debitResult = -2;
            GOTO DebitFinished;
        END;

        """ + "\n" + LockSql + "\n" + $$"""
        DECLARE @needed bigint = @count * @unit;
        DECLARE @globalTokens bigint, @sourceTokens bigint, @globalLast datetimeoffset(7), @sourceLast datetimeoffset(7),
                @retry bigint;
        SELECT @globalTokens = MAX(CASE WHEN limits.Kind = @globalKind THEN calculated.Remaining ELSE -@needed END),
               @sourceTokens = MAX(CASE WHEN limits.Kind = @kind THEN calculated.Remaining ELSE -@needed END),
               @globalLast = MAX(CASE WHEN limits.Kind = @globalKind THEN calculated.LastRefill ELSE @minTime END),
               @sourceLast = MAX(CASE WHEN limits.Kind = @kind THEN calculated.LastRefill ELSE @minTime END),
               @retry = MAX(calculated.RetryMicroseconds)
        FROM (VALUES (@globalKind, @global, @globalBurst * @unit, @globalRate, @needed),
                     (@kind, @source, @sourceBurst * @unit, @sourceRate, @needed)) limits(Kind, SourceId, Capacity, Rate, Needed)
        LEFT JOIN [logquota].[Buckets] AS bucket ON bucket.Kind = limits.Kind AND bucket.SourceId = limits.SourceId
        {{TokenBucketSql.CalculateDebit}};

        IF @retry > 0
        BEGIN
            SET @debitResult = @retry;
            GOTO DebitFinished;
        END;

        UPDATE bucket SET [Microtokens] = debit.Tokens, [LastRefill] = debit.LastRefill, [PolicyVersion] = @version
        FROM [logquota].[Buckets] AS bucket
        JOIN (VALUES (@globalKind, @global, @globalTokens, @globalLast),
                     (@kind, @source, @sourceTokens, @sourceLast)) debit(Kind, SourceId, Tokens, LastRefill)
            ON bucket.Kind = debit.Kind AND bucket.SourceId = debit.SourceId;
        IF @@ROWCOUNT < 2
            INSERT INTO [logquota].[Buckets] ([Kind], [SourceId], [Microtokens], [LastRefill], [PolicyVersion])
            SELECT debit.Kind, debit.SourceId, debit.Tokens, debit.LastRefill, @version
            FROM (VALUES (@globalKind, @global, @globalTokens, @globalLast),
                         (@kind, @source, @sourceTokens, @sourceLast)) debit(Kind, SourceId, Tokens, LastRefill)
            WHERE NOT EXISTS (SELECT 1 FROM [logquota].[Buckets] AS bucket
                              WHERE bucket.Kind = debit.Kind AND bucket.SourceId = debit.SourceId);
        SET @debitResult = 0;
        DebitFinished:
        """;

    private const string LockSql = """
        DECLARE @lockResult int;
        EXEC @lockResult = sys.sp_getapplock @Resource = N'Vigiloom.LogAdmission', @LockMode = 'Exclusive',
             @LockOwner = 'Transaction', @LockTimeout = 5000;
        IF @lockResult < 0
        BEGIN
            SET @debitResult = -1;
            GOTO DebitFinished;
        END;

        DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
        """;

    // One OTLP request may include several sources. Debit the global bucket once and
    // all source buckets together, so a rejected source cannot partially commit a batch.
    private const string MultiSourceSql = PolicySql + "\n" + """
        DECLARE @sources TABLE (SourceId uniqueidentifier PRIMARY KEY, Records int);
        INSERT INTO @sources SELECT CONVERT(uniqueidentifier, [key]), CONVERT(int, [value])
            FROM OPENJSON(@charges) WHERE CONVERT(int, [value]) > 0;
        IF @count > @globalBurst OR EXISTS (SELECT 1 FROM @sources WHERE Records > @sourceBurst)
        BEGIN
            SELECT CONVERT(bigint, -2);
            RETURN;
        END;
        """ + "\n" + LockSql + "\n" + $$"""
        DECLARE @debits TABLE (Kind tinyint, SourceId uniqueidentifier, Tokens bigint, LastRefill datetimeoffset(7), Retry bigint);
        INSERT INTO @debits
        SELECT limits.Kind, limits.SourceId, calculated.Remaining, calculated.LastRefill, calculated.RetryMicroseconds
        FROM (SELECT @globalKind, @global, @globalBurst * @unit, @globalRate, @count * @unit
              UNION ALL SELECT @kind, SourceId, @sourceBurst * @unit, @sourceRate, Records * @unit FROM @sources)
              limits(Kind, SourceId, Capacity, Rate, Needed)
        LEFT JOIN [logquota].[Buckets] AS bucket ON bucket.Kind = limits.Kind AND bucket.SourceId = limits.SourceId
        {{TokenBucketSql.CalculateDebit}};
        SELECT @debitResult = MAX(Retry) FROM @debits;
        IF @debitResult = 0
        BEGIN
            UPDATE bucket SET Microtokens = d.Tokens, LastRefill = d.LastRefill, PolicyVersion = @version
            FROM logquota.Buckets bucket JOIN @debits d ON bucket.Kind = d.Kind AND bucket.SourceId = d.SourceId;
            INSERT INTO logquota.Buckets (Kind, SourceId, Microtokens, LastRefill, PolicyVersion)
            SELECT d.Kind, d.SourceId, d.Tokens, d.LastRefill, @version FROM @debits d
            WHERE NOT EXISTS (SELECT 1 FROM logquota.Buckets b WHERE b.Kind = d.Kind AND b.SourceId = d.SourceId);
        END;
        DebitFinished:
        SELECT @debitResult;
        """;
}
