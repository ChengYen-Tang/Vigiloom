using System.Data;
using System.Data.Common;
using System.Text;
using Vigiloom.Observability.Domain;

namespace Vigiloom.Observability.Application;

internal static class ServiceReceptionAuthorization
{
    public static Task<ServiceReceptionBinding?> LockAsync(DbConnection connection, DbTransaction transaction,
        Guid serviceId, string serviceKey, string environment, CancellationToken token, string? serviceNamespace = null) =>
        LockBindingAsync(connection, transaction, serviceId,
            ServiceCandidate.ValidText(serviceKey, 128, nameof(serviceKey)),
            ServiceCandidate.ValidText(environment, 64, nameof(environment)),
            Encoding.Unicode.GetBytes(ServiceCandidate.ValidNamespace(serviceNamespace)), token);

    private static async Task<ServiceReceptionBinding?> LockBindingAsync(DbConnection connection, DbTransaction transaction,
        Guid serviceId, string serviceKey, string environment, byte[] namespaceBytes, CancellationToken token)
    {
        await using DbCommand service = connection.CreateCommand();
        service.Transaction = transaction;
        service.CommandText = "SELECT [Id], [ApprovedAt], [MetricSeriesScope] FROM [service].[Services] WITH (HOLDLOCK) " +
            "WHERE [Id] = @service AND [ServiceNamespaceBytes] = @namespace AND [ServiceKey] = @key " +
            "AND [Environment] = @environment AND [RevokedAt] IS NULL AND [ArchivedAt] IS NULL";
        Add(service, "@service", DbType.Guid, serviceId);
        Add(service, "@namespace", DbType.Binary, namespaceBytes, 256);
        Add(service, "@key", DbType.String, serviceKey, 128);
        Add(service, "@environment", DbType.String, environment, 64);
        await using DbDataReader reader = await service.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new ServiceReceptionBinding(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetGuid(2)) : null;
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

public sealed record ServiceReceptionBinding(Guid ServiceId, DateTimeOffset ApprovedAt, Guid MetricSeriesScope);
