using System.Data;
using System.Data.Common;
using System.Text;
using Vigiloom.Observability.Domain;

namespace Vigiloom.Observability.Application;

/// <summary>Locks the current source and approved binding for the caller's telemetry transaction.</summary>
public static class ServiceReceptionAuthorization
{
    private const string ActiveSource = """
        FROM [service].[Sources] WITH (HOLDLOCK) WHERE [Id] = @source AND [RevokedAt] IS NULL
        """;
    private const string ApprovedBinding = """
        WHERE [SourceId] = @source AND [ServiceNamespaceBytes] = @namespace AND [ServiceKey] = @key
            AND [Environment] = @environment AND [RevokedAt] IS NULL AND [ArchivedAt] IS NULL
        """;

    /// <summary>
    /// The source ID must come from a successfully authenticated source credential. The caller must
    /// retain the same open connection and transaction through its telemetry write and commit.
    /// A null result does not authorize a write and can still hold locks. End the transaction before
    /// attempting discovery, which acquires locks in a different order. Never cache or reuse a binding
    /// across transactions. Parse bounded input before taking locks; do not hold them during network IO.
    /// This method does not authenticate credentials.
    /// </summary>
    public static Task<ServiceReceptionBinding?> LockAsync(DbConnection connection, DbTransaction transaction,
        AuthenticatedSource source, string serviceKey, string environment, CancellationToken token, string? serviceNamespace = null) =>
        source.Version is { Length: 8 } ? LockCoreAsync(connection, transaction, source.SourceId, source.Version, serviceKey, environment, token, serviceNamespace) : Task.FromResult<ServiceReceptionBinding?>(null);

    internal static Task<ServiceReceptionBinding?> LockAsync(DbConnection connection, DbTransaction transaction,
        Guid sourceId, string serviceKey, string environment, CancellationToken token, string? serviceNamespace = null) =>
        LockCoreAsync(connection, transaction, sourceId, null, serviceKey, environment, token, serviceNamespace);

    private static async Task<ServiceReceptionBinding?> LockCoreAsync(DbConnection connection, DbTransaction transaction,
        Guid authenticatedSourceId, byte[]? version, string serviceKey, string environment, CancellationToken token, string? serviceNamespace)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (connection.State != ConnectionState.Open || !ReferenceEquals(transaction.Connection, connection))
            throw new InvalidOperationException("An open connection and its active transaction are required.");
        if (authenticatedSourceId.Version != 7) return null;
        serviceKey = ServiceCandidate.ValidText(serviceKey, 128, nameof(serviceKey));
        environment = ServiceCandidate.ValidText(environment, 64, nameof(environment));
        byte[] namespaceBytes = Encoding.Unicode.GetBytes(ServiceCandidate.ValidNamespace(serviceNamespace));
        if (!await LockSourceAsync(connection, transaction, authenticatedSourceId, version, token)) return null;
        return await LockBindingAsync(connection, transaction, authenticatedSourceId, serviceKey, environment, namespaceBytes, token);
    }

    internal static async Task<bool> LockSourceAsync(DbConnection connection, DbTransaction transaction,
        Guid authenticatedSourceId, byte[]? version, CancellationToken token)
    {
        if (authenticatedSourceId.Version != 7 || version is { Length: not 8 }) return false;
        // Lock the source first, matching discovery/approval/revocation order. HOLDLOCK retains
        // the lock until this same transaction commits or rolls back, including under RCSI.
        await using DbCommand source = connection.CreateCommand();
        source.Transaction = transaction;
        source.CommandText = "SELECT [Id] " + ActiveSource + (version is null ? "" : " AND [Version] = @version");
        Add(source, "@source", DbType.Guid, authenticatedSourceId);
        if (version is not null) Add(source, "@version", DbType.Binary, version, 8);
        return await source.ExecuteScalarAsync(token) is not null;
    }

    // Discovery may call Resources after this command. Keep only the source lock across that call.
    internal static async Task<DiscoveryBindingStatus> ReadForDiscoveryAsync(DbConnection connection, DbTransaction transaction,
        AuthenticatedSource source, string? key, string environment, byte[] namespaceBytes, CancellationToken token)
    {
        if (source.SourceId.Version != 7 || source.Version is not { Length: 8 }) return DiscoveryBindingStatus.SourceUnavailable;
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            IF NOT EXISTS (SELECT 1 {{ActiveSource}} AND [Version] = @version)
                SELECT 0;
            ELSE IF @key IS NOT NULL AND EXISTS (SELECT 1 FROM [service].[Services] WITH (READCOMMITTED) {{ApprovedBinding}})
                SELECT 1;
            ELSE
                SELECT 2;
            """;
        Add(command, "@source", DbType.Guid, source.SourceId);
        Add(command, "@version", DbType.Binary, source.Version, 8);
        Add(command, "@namespace", DbType.Binary, namespaceBytes, 256);
        Add(command, "@key", DbType.String, (object?)key ?? DBNull.Value, 128);
        Add(command, "@environment", DbType.String, environment, 64);
        return (DiscoveryBindingStatus)Convert.ToInt32(await command.ExecuteScalarAsync(token));
    }

    // Keep the same source -> binding -> instance policy -> service lock order as the multi-service path.
    internal static async Task<LockedReceptionBinding> LockSingleBatchAsync(DbConnection connection, DbTransaction transaction,
        Guid sourceId, byte[] version, string serviceKey, string environment, string serviceNamespace, bool readStability, CancellationToken token)
    {
        if (sourceId.Version != 7 || version.Length != 8) return new(ReceptionBindingStatus.SourceUnavailable);
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            IF NOT EXISTS (SELECT 1 {{ActiveSource}} AND [Version] = @version)
            BEGIN
                SELECT 0;
                RETURN;
            END;

            DECLARE @serviceId uniqueidentifier, @approvedAt datetimeoffset(7);
            SELECT @serviceId = [Id], @approvedAt = [ApprovedAt] FROM [service].[Services] WITH (HOLDLOCK) {{ApprovedBinding}};

            DECLARE @perService int = @defaultPerService, @total int = @defaultTotal;
            SELECT @perService = [PerService], @total = [Total] {{ServiceInstanceResolver.CentralPolicy}};
            IF @serviceId IS NOT NULL
            BEGIN
                DECLARE @resource nvarchar(255) = N'{{ServiceInstanceResolver.ServiceLockPrefix}}' + LOWER(CONVERT(nvarchar(36), @serviceId));
                DECLARE @lockResult int;
                EXEC @lockResult = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 5000;
                IF @lockResult < 0
                BEGIN
                    SELECT 1;
                    RETURN;
                END;
            END;
            DECLARE @received datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
            DECLARE @stability nvarchar(max);
            IF @readStability = 1
                SELECT @stability = [StabilitySettingsJson] FROM [service].[TelemetryRetentionSettings] WHERE [Slot] = 1;
            SELECT 2, @serviceId, @approvedAt, @perService, @total, @received, @stability;
            """;
        Add(command, "@source", DbType.Guid, sourceId);
        Add(command, "@version", DbType.Binary, version, 8);
        Add(command, "@namespace", DbType.Binary, Encoding.Unicode.GetBytes(ServiceCandidate.ValidNamespace(serviceNamespace)), 256);
        Add(command, "@key", DbType.String, ServiceCandidate.ValidText(serviceKey, 128, nameof(serviceKey)), 128);
        Add(command, "@environment", DbType.String, ServiceCandidate.ValidText(environment, 64, nameof(environment)), 64);
        Add(command, "@defaultPerService", DbType.Int32, ServiceInstanceResolver.DefaultLimits.PerService);
        Add(command, "@defaultTotal", DbType.Int32, ServiceInstanceResolver.DefaultLimits.Total);
        Add(command, "@readStability", DbType.Boolean, readStability);
        await using DbDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing telemetry authorization result.");
        ReceptionBindingStatus status = (ReceptionBindingStatus)reader.GetInt32(0);
        if (status != ReceptionBindingStatus.Ready) return new(status);
        ServiceReceptionBinding? binding = reader.IsDBNull(1) ? null : new(reader.GetGuid(1), reader.GetFieldValue<DateTimeOffset>(2), sourceId);
        return new(status, binding, new(reader.GetInt32(3), reader.GetInt32(4)), reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    // Only for a source already authorized by this transaction.
    internal static Task<ServiceReceptionBinding?> LockBindingAsync(DbConnection connection, DbTransaction transaction,
        Guid authenticatedSourceId, string serviceKey, string environment, string? serviceNamespace, CancellationToken token) =>
        LockBindingAsync(connection, transaction, authenticatedSourceId,
            ServiceCandidate.ValidText(serviceKey, 128, nameof(serviceKey)),
            ServiceCandidate.ValidText(environment, 64, nameof(environment)),
            Encoding.Unicode.GetBytes(ServiceCandidate.ValidNamespace(serviceNamespace)), token);

    private static async Task<ServiceReceptionBinding?> LockBindingAsync(DbConnection connection, DbTransaction transaction,
        Guid authenticatedSourceId, string serviceKey, string environment, byte[] namespaceBytes, CancellationToken token)
    {
        await using DbCommand service = connection.CreateCommand();
        service.Transaction = transaction;
        service.CommandText = "SELECT [Id], [ApprovedAt] FROM [service].[Services] WITH (HOLDLOCK) " + ApprovedBinding;
        Add(service, "@source", DbType.Guid, authenticatedSourceId);
        Add(service, "@namespace", DbType.Binary, namespaceBytes, 256);
        Add(service, "@key", DbType.String, serviceKey, 128);
        Add(service, "@environment", DbType.String, environment, 64);
        await using DbDataReader reader = await service.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new ServiceReceptionBinding(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), authenticatedSourceId) : null;
    }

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

internal enum DiscoveryBindingStatus { SourceUnavailable = 0, Known = 1, Unknown = 2 }

internal enum ReceptionBindingStatus { SourceUnavailable = 0, Busy = 1, Ready = 2 }

internal readonly record struct LockedReceptionBinding(ReceptionBindingStatus Status, ServiceReceptionBinding? Binding = null,
    InstanceLimits Limits = default, DateTimeOffset ReceivedAt = default, string? StabilitySettingsJson = null);

public sealed record ServiceReceptionBinding(Guid ServiceId, DateTimeOffset ApprovedAt, Guid SourceId);
