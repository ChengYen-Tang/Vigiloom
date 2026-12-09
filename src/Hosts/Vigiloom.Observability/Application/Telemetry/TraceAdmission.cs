using System.Data;
using System.Data.Common;
using System.Text.Json;

using Vigiloom.Infrastructure.LogAdmission;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>A count for an authenticated source and a service authorized in the same transaction.</summary>
public readonly record struct TraceSource(Guid SourceId, Guid ServiceId, int Count);

/// <summary>Atomically admits trace spans against separate central and per-service-source budgets.</summary>
public sealed class TraceAdmission
{
    private readonly DbConnection connection;
    private readonly DbTransaction transaction;
    private readonly Policy policy;
    private readonly Demand[] demand;

    private TraceAdmission(DbConnection connection, DbTransaction transaction, Policy policy, Demand[] demand)
        => (this.connection, this.transaction, this.policy, this.demand) = (connection, transaction, policy, demand);

    /// <remarks>The caller must authenticate and revalidate each service in this transaction. Call once per transaction with the entire batch.</remarks>
    public static async Task<LogAdmissionResult> AdmitAsync(DbConnection connection, DbTransaction transaction,
        IReadOnlyCollection<TraceSource> sources, CancellationToken token)
    {
        TraceAdmission? admission = await PrepareAsync(connection, transaction, sources, token);
        return admission is null ? new(LogAdmissionStatus.BatchTooLarge) : await admission.ChargeAsync(token);
    }

    /// <summary>Validates the burst against a policy held stable until the caller's transaction ends.</summary>
    internal static async Task<TraceAdmission?> PrepareAsync(DbConnection connection, DbTransaction transaction,
        IReadOnlyCollection<TraceSource> sources, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(sources);
        if (connection.State != ConnectionState.Open || !ReferenceEquals(transaction.Connection, connection))
            throw new InvalidOperationException("An open connection and its active transaction are required.");
        if (sources.Count == 0 || sources.Count > 256 || sources.Any(x => x.SourceId.Version != 7 || x.ServiceId.Version != 7 || x.Count <= 0))
            throw new ArgumentException("Authenticated service sources and positive counts are required.", nameof(sources));
        (Guid SourceId, Guid ServiceId, long Count)[] groups = sources
            .AggregateBy(static source => (source.SourceId, source.ServiceId), 0L, static (count, source) => count + source.Count)
            .Select(static group => (group.Key.SourceId, group.Key.ServiceId, Count: group.Value))
            .OrderBy(static group => group.SourceId).ThenBy(static group => group.ServiceId).ToArray();
        long total = groups.Sum(x => x.Count);
        Policy policy = await ReadPolicyAsync(connection, transaction, token);
        if (total > policy.GlobalBurst || groups.Any(x => x.Count > policy.SourceBurst)) return null;
        Demand[] demand = new Demand[groups.Length + 1];
        demand[0] = new(Guid.Empty, Guid.Empty, total * TokenBucket.Unit);
        for (int i = 0; i < groups.Length; i++)
            demand[i + 1] = new(groups[i].SourceId, groups[i].ServiceId, groups[i].Count * TokenBucket.Unit);
        return new(connection, transaction, policy, demand);
    }

    /// <summary>Charges the prepared demand once, as the last step before committing its writes.</summary>
    internal async Task<LogAdmissionResult> ChargeAsync(CancellationToken token)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        if (demand.Length == 2)
        {
            Demand source = demand[1];
            command.CommandText = SingleGroupChargeSql;
            Add(command, "@source", DbType.Guid, source.SourceId);
            Add(command, "@service", DbType.Guid, source.ServiceId);
            Add(command, "@needed", DbType.Int64, source.Microtokens);
        }
        else
        {
            command.CommandText = BatchChargeSql;
            Add(command, "@demand", DbType.String, JsonSerializer.Serialize(demand), -1);
        }
        Add(command, "@global", DbType.Guid, Guid.Empty);
        Add(command, "@sourceCapacity", DbType.Int64, policy.SourceBurst * TokenBucket.Unit);
        Add(command, "@sourceRate", DbType.Int32, policy.SourceRate);
        Add(command, "@globalCapacity", DbType.Int64, policy.GlobalBurst * TokenBucket.Unit);
        Add(command, "@globalRate", DbType.Int32, policy.GlobalRate);
        Add(command, "@version", DbType.Binary, policy.Version, 8);
        Add(command, "@updatedAt", DbType.DateTimeOffset, policy.UpdatedAt);
        return await TokenBucketSql.ExecuteDebitAsync(command, token);
    }

    private static async Task<Policy> ReadPolicyAsync(DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        await using DbCommand command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT [SourceRate],[SourceBurst],[GlobalRate],[GlobalBurst],[Version],[UpdatedAt] FROM [logquota].[TracePolicies] WITH (HOLDLOCK) WHERE [Name] = N'central'";
        await using DbDataReader reader = await command.ExecuteReaderAsync(token);
        LogQuotaValues defaults = LogQuotaValues.TraceDefault;
        return await reader.ReadAsync(token) ? new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetFieldValue<byte[]>(4), reader.GetFieldValue<DateTimeOffset>(5))
            : new(defaults.SourceRate, defaults.SourceBurst, defaults.GlobalRate, defaults.GlobalBurst, [], DateTimeOffset.MinValue);
    }

    private const string AcquireChargeLockSql = """
        DECLARE @lockResult int;
        EXEC @lockResult = sys.sp_getapplock @Resource = N'Vigiloom.TraceAdmission',
            @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000;
        IF @lockResult < 0
        BEGIN
            SELECT CAST(-1 AS bigint);
            RETURN;
        END;
        DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
        """;

    private const string SingleGroupChargeSql = $$"""
        SET NOCOUNT ON;
        {{AcquireChargeLockSql}}
        DECLARE @minTime datetimeoffset(7) = '0001-01-01T00:00:00+00:00';
        DECLARE @globalTokens bigint, @sourceTokens bigint, @globalLast datetimeoffset(7), @sourceLast datetimeoffset(7), @retry bigint;
        SELECT @globalTokens = MAX(CASE WHEN limits.SourceId = @global THEN calculated.Remaining ELSE -@needed END),
               @sourceTokens = MAX(CASE WHEN limits.SourceId = @source THEN calculated.Remaining ELSE -@needed END),
               @globalLast = MAX(CASE WHEN limits.SourceId = @global THEN calculated.LastRefill ELSE @minTime END),
               @sourceLast = MAX(CASE WHEN limits.SourceId = @source THEN calculated.LastRefill ELSE @minTime END),
               @retry = MAX(calculated.RetryMicroseconds)
        FROM (VALUES (@global, @global, @globalCapacity, @globalRate, @needed),
                     (@source, @service, @sourceCapacity, @sourceRate, @needed)) limits(SourceId, ServiceId, Capacity, Rate, Needed)
        LEFT JOIN [logquota].[TraceBuckets] AS bucket ON bucket.SourceId = limits.SourceId AND bucket.ServiceId = limits.ServiceId
        {{TokenBucketSql.CalculateDebit}};

        IF @retry > 0
        BEGIN
            SELECT @retry;
            RETURN;
        END;

        UPDATE bucket SET Microtokens = charge.Remaining, LastRefill = charge.LastRefill, PolicyVersion = @version
        FROM [logquota].[TraceBuckets] AS bucket
        JOIN (VALUES (@global, @global, @globalTokens, @globalLast),
                     (@source, @service, @sourceTokens, @sourceLast)) charge(SourceId, ServiceId, Remaining, LastRefill)
            ON charge.SourceId = bucket.SourceId AND charge.ServiceId = bucket.ServiceId;
        IF @@ROWCOUNT < 2
            INSERT [logquota].[TraceBuckets] (SourceId, ServiceId, Microtokens, LastRefill, PolicyVersion)
            SELECT charge.SourceId, charge.ServiceId, charge.Remaining, charge.LastRefill, @version
            FROM (VALUES (@global, @global, @globalTokens, @globalLast),
                         (@source, @service, @sourceTokens, @sourceLast)) charge(SourceId, ServiceId, Remaining, LastRefill)
            WHERE NOT EXISTS (SELECT 1 FROM [logquota].[TraceBuckets] AS bucket
                              WHERE bucket.SourceId = charge.SourceId AND bucket.ServiceId = charge.ServiceId);
        SELECT CAST(0 AS bigint);
        """;

    private const string BatchChargeSql = $$"""
        SET NOCOUNT ON;
        DECLARE @charges TABLE (
            SourceId uniqueidentifier NOT NULL, ServiceId uniqueidentifier NOT NULL,
            Needed bigint NOT NULL, Remaining bigint NULL, LastRefill datetimeoffset(7) NULL, RetryMicroseconds bigint NULL,
            PRIMARY KEY (SourceId, ServiceId)
        );
        INSERT @charges (SourceId, ServiceId, Needed)
        SELECT SourceId, ServiceId, Microtokens
        FROM OPENJSON(@demand) WITH (SourceId uniqueidentifier, ServiceId uniqueidentifier, Microtokens bigint);

        {{AcquireChargeLockSql}}
        UPDATE charge SET Remaining = calculated.Remaining, LastRefill = calculated.LastRefill,
            RetryMicroseconds = calculated.RetryMicroseconds
        FROM @charges AS charge
        LEFT JOIN [logquota].[TraceBuckets] AS bucket ON bucket.SourceId = charge.SourceId AND bucket.ServiceId = charge.ServiceId
        CROSS APPLY (VALUES (
            CASE WHEN charge.SourceId = @global THEN @globalCapacity ELSE @sourceCapacity END,
            CASE WHEN charge.SourceId = @global THEN @globalRate ELSE @sourceRate END,
            charge.Needed
        )) limits(Capacity, Rate, Needed)
        {{TokenBucketSql.CalculateDebit}};

        DECLARE @retry bigint = (SELECT MAX(RetryMicroseconds) FROM @charges);
        IF @retry > 0
        BEGIN
            SELECT @retry;
            RETURN;
        END;

        UPDATE bucket SET Microtokens = charge.Remaining, LastRefill = charge.LastRefill, PolicyVersion = @version
        FROM [logquota].[TraceBuckets] AS bucket
        JOIN @charges AS charge ON charge.SourceId = bucket.SourceId AND charge.ServiceId = bucket.ServiceId;
        IF @@ROWCOUNT < (SELECT COUNT(*) FROM @charges)
            INSERT [logquota].[TraceBuckets] (SourceId, ServiceId, Microtokens, LastRefill, PolicyVersion)
            SELECT charge.SourceId, charge.ServiceId, charge.Remaining, charge.LastRefill, @version
            FROM @charges AS charge
            WHERE NOT EXISTS (SELECT 1 FROM [logquota].[TraceBuckets] AS bucket
                              WHERE bucket.SourceId = charge.SourceId AND bucket.ServiceId = charge.ServiceId);
        SELECT CAST(0 AS bigint);
        """;

    private static void Add(DbCommand command, string name, DbType type, object value, int size = 0)
    {
        DbParameter? parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.DbType = type; parameter.Value = value;
        if (size != 0) parameter.Size = size;
        command.Parameters.Add(parameter);
    }

    private sealed record Policy(int SourceRate, int SourceBurst, int GlobalRate, int GlobalBurst, byte[] Version, DateTimeOffset UpdatedAt);
    private readonly record struct Demand(Guid SourceId, Guid ServiceId, long Microtokens);
}
