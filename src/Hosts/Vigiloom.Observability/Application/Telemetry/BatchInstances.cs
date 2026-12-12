using System.Data.Common;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Reuses an instance resolution only while the export's transaction holds its service lock.</summary>
internal sealed class BatchInstances(DbConnection connection, DbTransaction transaction, Guid sourceId, InstanceLimits limits,
    Dictionary<ServiceKey, ServiceReceptionBinding?> bindings)
{
    private readonly Dictionary<(Guid ServiceId, string? ExternalId), InstanceResolution> resolved = [];
    // The first creation holds global admission until this transaction ends.
    private long? countedTotal;

    internal ServiceReceptionBinding? GetBinding(ServiceKey key) => bindings[key];

    internal async ValueTask<InstanceResolution> ResolveAsync(ServiceKey serviceKey, string? externalId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ServiceReceptionBinding? service = GetBinding(serviceKey);
        if (service is null) return new(InstanceResolutionStatus.Unauthorized, null, null);
        (Guid, string?) key = (service.ServiceId, externalId);
        if (resolved.TryGetValue(key, out InstanceResolution? existing)) return existing;
        (InstanceResolution instance, long? total) = await ServiceInstanceResolver.ResolveLockedAsync(connection, transaction, sourceId,
            service, limits, externalId, countedTotal, token);
        countedTotal = total;
        resolved.Add(key, instance);
        return instance;
    }
}
