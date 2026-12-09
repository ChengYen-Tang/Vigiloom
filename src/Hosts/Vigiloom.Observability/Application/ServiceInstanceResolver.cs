using System.Data;
using System.Data.Common;
using System.Text;

namespace Vigiloom.Observability.Application;

public enum InstanceResolutionStatus { Resolved, Unidentified, Unauthorized, Retired, CapacityReached, Busy }

public sealed record InstanceResolution(InstanceResolutionStatus Status, ServiceReceptionBinding? Service, Guid? InstanceId);

internal readonly record struct InstanceLimits(int PerService, int Total);

/// <summary>Resolves instance identity within an authenticated receiver's write transaction.</summary>
public static class ServiceInstanceResolver
{
    private static readonly Encoding StrictUnicode = new UnicodeEncoding(false, false, true);

    /// <remarks>
    /// The source comes from credential authentication, not telemetry. Keep this connection and
    /// transaction through the write and commit; end it before discovery or network operations.
    /// Ordinarily a transaction must process only one logical service. A batch coordinator may
    /// process multiple services only after locking the instance policy and all participating
    /// service locks in a consistent order, before any resolver obtains global instance admission.
    /// No result authorizes an event older than the returned service's approval time.
    /// </remarks>
    internal static async Task<InstanceResolution> ResolveAsync(DbConnection connection, DbTransaction transaction,
        Guid authenticatedSourceId, string serviceKey, string environment, string? externalId, CancellationToken token, string? serviceNamespace = null)
    {
        byte[]? key = EncodeInstanceId(externalId);
        ServiceReceptionBinding? service = await ServiceReceptionAuthorization.LockAsync(connection, transaction, authenticatedSourceId, serviceKey, environment, token, serviceNamespace);
        if (service is null) return new(InstanceResolutionStatus.Unauthorized, null, null);
        if (key is null) return new(InstanceResolutionStatus.Unidentified, service, null);

        InstanceLimits limits = await LockLimitsAsync(connection, transaction, token);

        // All instance mutations must use this same order: authorization, service lock, global
        // admission lock only for creation. Existing instances do not take the global lock.
        if (!await LockServiceAsync(connection, transaction, service.ServiceId, token))
            return new(InstanceResolutionStatus.Busy, service, null);

        return await ResolveLockedAsync(connection, transaction, authenticatedSourceId, service, limits, externalId, key, token);
    }

    internal static async Task<InstanceLimits> LockLimitsAsync(DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        // Keep the effective policy stable until commit, including when the default has not yet been saved.
        await using DbCommand policy = connection.CreateCommand();
        policy.Transaction = transaction;
        policy.CommandText = "SELECT [PerService], [Total] FROM [service].[InstancePolicies] WITH (HOLDLOCK) WHERE [Name] = N'central'";
        await using DbDataReader reader = await policy.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetInt32(0), reader.GetInt32(1)) : new(1_000, 100_000);
    }

    // The batch has already authorized the source and binding and acquired the policy and service locks.
    internal static Task<InstanceResolution> ResolveLockedAsync(DbConnection connection, DbTransaction transaction,
        Guid sourceId, ServiceReceptionBinding service, InstanceLimits limits, string? externalId, CancellationToken token) =>
        ResolveLockedAsync(connection, transaction, sourceId, service, limits, externalId, EncodeInstanceId(externalId), token);

    private static async Task<InstanceResolution> ResolveLockedAsync(DbConnection connection, DbTransaction transaction,
        Guid sourceId, ServiceReceptionBinding service, InstanceLimits limits, string? externalId, byte[]? key, CancellationToken token)
    {
        if (key is null) return new(InstanceResolutionStatus.Unidentified, service, null);
        await using (DbCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT TOP (1) [Id], [RetiredAt] FROM [service].[Instances] WHERE [ServiceId] = @service AND [SourceScopeId] = @source AND [ExternalInstanceIdBytes] = @key ORDER BY CASE WHEN [RetiredAt] IS NULL THEN 0 ELSE 1 END";
            Add(find, "@service", DbType.Guid, service.ServiceId);
            Add(find, "@source", DbType.Guid, sourceId);
            Add(find, "@key", DbType.Binary, key, 512);
            await using DbDataReader reader = await find.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                return reader.IsDBNull(1) ? new(InstanceResolutionStatus.Resolved, service, reader.GetGuid(0)) : new(InstanceResolutionStatus.Retired, service, null);
        }

        if (!await LockAsync(connection, transaction, "Vigiloom.ServiceInstances.Admission", token))
            return new(InstanceResolutionStatus.Busy, service, null);
        await using DbCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            IF (SELECT COUNT_BIG(*) FROM [service].[Instances] WHERE [ServiceId] = @service) >= @serviceLimit
               OR (SELECT COUNT_BIG(*) FROM [service].[Instances]) >= @totalLimit
                SELECT CAST(NULL AS uniqueidentifier);
            ELSE
            BEGIN
                INSERT INTO [service].[Instances] ([Id], [ServiceId], [SourceScopeId], [ExternalInstanceId], [CreatedAt], [UpdatedAt])
                VALUES (@id, @service, @source, @external, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'), TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'));
                SELECT @id;
            END
            """;
        Guid id = Guid.CreateVersion7();
        Add(insert, "@id", DbType.Guid, id);
        Add(insert, "@service", DbType.Guid, service.ServiceId);
        Add(insert, "@source", DbType.Guid, sourceId);
        Add(insert, "@external", DbType.String, externalId!, 256);
        Add(insert, "@serviceLimit", DbType.Int32, limits.PerService);
        Add(insert, "@totalLimit", DbType.Int32, limits.Total);
        object? inserted = await insert.ExecuteScalarAsync(token);
        return inserted is Guid created ? new(InstanceResolutionStatus.Resolved, service, created) : new(InstanceResolutionStatus.CapacityReached, service, null);
    }

    private static byte[]? EncodeInstanceId(string? externalId)
    {
        if (string.IsNullOrEmpty(externalId)) return null;
        if (externalId.Length > 256) throw new ArgumentException("Instance ID exceeds 256 UTF-16 code units.", nameof(externalId));
        try { return StrictUnicode.GetBytes(externalId); }
        catch (EncoderFallbackException ex) { throw new ArgumentException("Instance ID must be valid Unicode.", nameof(externalId), ex); }
    }

    private static async Task<bool> LockAsync(DbConnection connection, DbTransaction transaction, string resource, CancellationToken token)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @r";
        Add(command, "@resource", DbType.String, resource, 255);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token)) >= 0;
    }

    internal static Task<bool> LockServiceAsync(DbConnection connection, DbTransaction transaction, Guid serviceId, CancellationToken token) =>
        LockAsync(connection, transaction, $"Vigiloom.ServiceInstances.{serviceId:D}", token);

    private static void Add(DbCommand command, string name, DbType type, object value, int size = 0)
    {
        DbParameter? parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        if (size != 0) parameter.Size = size;
        command.Parameters.Add(parameter);
    }
}
