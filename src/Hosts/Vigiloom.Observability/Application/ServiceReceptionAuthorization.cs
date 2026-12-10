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
        return await reader.ReadAsync(token) ? new ServiceReceptionBinding(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1)) : null;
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

public sealed record ServiceReceptionBinding(Guid ServiceId, DateTimeOffset ApprovedAt);
