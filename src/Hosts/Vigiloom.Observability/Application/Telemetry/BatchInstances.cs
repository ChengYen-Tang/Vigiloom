using System.Data.Common;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Reuses an instance resolution only while the export's transaction holds its service lock.</summary>
internal sealed class BatchInstances(DbConnection connection, DbTransaction transaction, Guid sourceId)
{
    private readonly Dictionary<(ServiceKey Service, string? ExternalId), InstanceResolution> resolved = [];

    internal async ValueTask<InstanceResolution> ResolveAsync(ServiceKey service, string? externalId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        (ServiceKey, string?) key = (service, externalId);
        if (resolved.TryGetValue(key, out InstanceResolution? existing)) return existing;
        InstanceResolution instance = await ServiceInstanceResolver.ResolveAsync(connection, transaction, sourceId,
            service.Name, service.Environment, externalId, token, service.Namespace);
        resolved.Add(key, instance);
        return instance;
    }
}
