using System.Data;
using System.Data.Common;
using System.Text.Json;

using Microsoft.Data.SqlClient;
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
        string keys = JsonSerializer.Serialize(demand.Select(entry => new { entry.SourceId, entry.ServiceId }));
        BucketSnapshot? snapshot = await LockAndReadAsync(connection, transaction, keys, token);
        if (snapshot is null) return new(LogAdmissionStatus.Busy);

        BucketUpdate[] updates = new BucketUpdate[demand.Length];
        long wait = 0;
        for (int i = 0; i < demand.Length; i++)
        {
            Demand entry = demand[i];
            int rate = i == 0 ? policy.GlobalRate : policy.SourceRate;
            int capacity = i == 0 ? policy.GlobalBurst : policy.SourceBurst;
            snapshot.Buckets.TryGetValue((entry.SourceId, entry.ServiceId), out TokenBucket.State? existing);
            TokenBucket.State bucket = TokenBucket.Refill(existing, capacity, rate, policy.Version, policy.UpdatedAt, snapshot.Now);
            long remaining = bucket.Tokens - entry.Microtokens;
            wait = Math.Max(wait, TokenBucket.RetryMicroseconds(-remaining, rate, bucket.LastRefill, snapshot.Now));
            updates[i] = new(entry.SourceId, entry.ServiceId, remaining, bucket.LastRefill, bucket.Exists);
        }
        if (wait > 0) return new(LogAdmissionStatus.RateLimited, TimeSpan.FromTicks(wait * 10));
        await SaveAsync(connection, transaction, updates, policy.Version, token);
        return new(LogAdmissionStatus.Accepted);
    }

    private static async Task<Policy> ReadPolicyAsync(DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        await using DbCommand command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT [SourceRate],[SourceBurst],[GlobalRate],[GlobalBurst],[Version],[UpdatedAt] FROM [logquota].[TracePolicies] WITH (HOLDLOCK) WHERE [Name] = N'central'";
        await using DbDataReader reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetFieldValue<byte[]>(4), reader.GetFieldValue<DateTimeOffset>(5))
            : new(200, 1_000, 2_000, 4_000, [], DateTimeOffset.MinValue);
    }

    private static async Task<BucketSnapshot?> LockAndReadAsync(DbConnection connection, DbTransaction transaction, string keys, CancellationToken token)
    {
        await using DbCommand command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            DECLARE @lockResult int;
            EXEC @lockResult = sys.sp_getapplock @Resource = N'Vigiloom.TraceAdmission',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000;
            IF @lockResult < 0
                SELECT CAST(NULL AS datetimeoffset);
            ELSE
            BEGIN
                SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
                SELECT bucket.[SourceId], bucket.[ServiceId], bucket.[Microtokens], bucket.[LastRefill], bucket.[PolicyVersion]
                FROM OPENJSON(@keys) WITH (SourceId uniqueidentifier, ServiceId uniqueidentifier) demand
                JOIN [logquota].[TraceBuckets] bucket
                    ON bucket.[SourceId] = demand.SourceId AND bucket.[ServiceId] = demand.ServiceId;
            END
            """;
        Add(command, "@keys", DbType.String, keys, -1);
        await using DbDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token) || reader.IsDBNull(0)) return null;
        DateTimeOffset now = reader.GetFieldValue<DateTimeOffset>(0);
        Dictionary<(Guid, Guid), TokenBucket.State> buckets = [];
        await reader.NextResultAsync(token);
        while (await reader.ReadAsync(token))
            buckets.Add((reader.GetGuid(0), reader.GetGuid(1)),
                new(reader.GetInt64(2), reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<byte[]>(4), true));
        return new(now, buckets);
    }

    private static async Task SaveAsync(DbConnection connection, DbTransaction transaction, BucketUpdate[] updates, byte[] version, CancellationToken token)
    {
        await using DbBatch batch = connection.CreateBatch();
        batch.Transaction = transaction;
        foreach (BucketUpdate update in updates)
        {
            DbBatchCommand command = batch.CreateBatchCommand();
            command.CommandText = update.AlreadyExists
                ? """
                    UPDATE [logquota].[TraceBuckets] SET [Microtokens] = @tokens, [LastRefill] = @last, [PolicyVersion] = @version
                    WHERE [SourceId] = @source AND [ServiceId] = @service
                    """
                : """
                    INSERT [logquota].[TraceBuckets] ([SourceId], [ServiceId], [Microtokens], [LastRefill], [PolicyVersion])
                    VALUES (@source, @service, @tokens, @last, @version)
                    """;
            command.Parameters.Add(new SqlParameter("@source", SqlDbType.UniqueIdentifier) { Value = update.SourceId });
            command.Parameters.Add(new SqlParameter("@service", SqlDbType.UniqueIdentifier) { Value = update.ServiceId });
            command.Parameters.Add(new SqlParameter("@tokens", SqlDbType.BigInt) { Value = update.Microtokens });
            command.Parameters.Add(new SqlParameter("@last", SqlDbType.DateTimeOffset) { Value = update.LastRefill });
            command.Parameters.Add(new SqlParameter("@version", SqlDbType.VarBinary, 8) { Value = version });
            batch.BatchCommands.Add(command);
        }
        await batch.ExecuteNonQueryAsync(token);
    }

    private static void Add(DbCommand command, string name, DbType type, object value, int size = 0)
    {
        DbParameter? parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.DbType = type; parameter.Value = value;
        if (size != 0) parameter.Size = size;
        command.Parameters.Add(parameter);
    }

    private sealed record Policy(int SourceRate, int SourceBurst, int GlobalRate, int GlobalBurst, byte[] Version, DateTimeOffset UpdatedAt);
    private readonly record struct Demand(Guid SourceId, Guid ServiceId, long Microtokens);
    private readonly record struct BucketUpdate(Guid SourceId, Guid ServiceId, long Microtokens, DateTimeOffset LastRefill, bool AlreadyExists);
    private sealed record BucketSnapshot(DateTimeOffset Now, Dictionary<(Guid SourceId, Guid ServiceId), TokenBucket.State> Buckets);
}
