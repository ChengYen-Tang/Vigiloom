using System.Data;
using System.Data.Common;
using System.Text;

namespace Vigiloom.Observability.Application;

public enum InstanceResolutionStatus { Resolved, Unidentified, Unauthorized, Retired, Busy }

public sealed record InstanceResolution(InstanceResolutionStatus Status, ServiceReceptionBinding? Service, Guid? InstanceId);

/// <summary>Resolves instance identity within an authenticated receiver's write transaction.</summary>
public static class ServiceInstanceResolver
{
    internal const string ServiceLockPrefix = "Vigiloom.ServiceInstances.";

    private static readonly Encoding StrictUnicode = new UnicodeEncoding(false, false, true);

    /// <remarks>
    /// The service ID must be resolved by the trusted caller. Keep this connection and
    /// transaction through the write and commit; end it before discovery or network operations.
    /// For multi-service exports, acquire all service locks in a consistent order.
    /// No result authorizes an event older than the returned service's approval time.
    /// </remarks>
    internal static async Task<InstanceResolution> ResolveAsync(DbConnection connection, DbTransaction transaction,
        Guid approvedServiceId, string serviceKey, string environment, string? externalId, CancellationToken token, string? serviceNamespace = null)
    {
        byte[]? key = EncodeInstanceId(externalId);
        ServiceReceptionBinding? service = await ServiceReceptionAuthorization.LockAsync(connection, transaction, approvedServiceId, serviceKey, environment, token, serviceNamespace);
        if (service is null) return new(InstanceResolutionStatus.Unauthorized, null, null);
        if (key is null) return new(InstanceResolutionStatus.Unidentified, service, null);

        if (!await LockServiceAsync(connection, transaction, service.ServiceId, token))
            return new(InstanceResolutionStatus.Busy, service, null);

        return await ResolveLockedAsync(connection, transaction, service, externalId, key, token);
    }

    internal static Task<InstanceResolution> ResolveLockedAsync(DbConnection connection, DbTransaction transaction,
        ServiceReceptionBinding service, string? externalId, CancellationToken token) =>
        ResolveLockedAsync(connection, transaction, service, externalId, EncodeInstanceId(externalId), token);

    private static async Task<InstanceResolution> ResolveLockedAsync(DbConnection connection, DbTransaction transaction,
        ServiceReceptionBinding service, string? externalId, byte[]? key, CancellationToken token)
    {
        if (key is null) return new(InstanceResolutionStatus.Unidentified, service, null);
        await using (DbCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            // SQL Server sorts NULL first. The existing index can stop at the first match.
            find.CommandText = """
                SELECT TOP (1) [Id], [RetiredAt] FROM [service].[Instances]
                WHERE [ServiceId] = @service AND [ExternalInstanceIdBytes] = @key
                ORDER BY [RetiredAt] ASC
                """;
            Add(find, "@service", DbType.Guid, service.ServiceId);
            Add(find, "@key", DbType.Binary, key, 512);
            await using DbDataReader reader = await find.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                return reader.IsDBNull(1) ? new(InstanceResolutionStatus.Resolved, service, reader.GetGuid(0)) : new(InstanceResolutionStatus.Retired, service, null);
        }

        await using DbCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO [service].[Instances] ([Id], [ServiceId], [ExternalInstanceId], [CreatedAt], [UpdatedAt])
            VALUES (@id, @service, @external, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'), TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'));
            """;
        Guid id = Guid.CreateVersion7();
        Add(insert, "@id", DbType.Guid, id);
        Add(insert, "@service", DbType.Guid, service.ServiceId);
        Add(insert, "@external", DbType.String, externalId!, 256);
        await insert.ExecuteNonQueryAsync(token);
        return new(InstanceResolutionStatus.Resolved, service, id);
    }

    internal static byte[]? EncodeInstanceId(string? externalId)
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
        LockAsync(connection, transaction, $"{ServiceLockPrefix}{serviceId:D}", token);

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
