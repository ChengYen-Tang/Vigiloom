using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

internal sealed record ServiceKey(string Name, string Environment, string Namespace)
{
    internal static ServiceKey From(ResourceIdentity identity) => new(identity.ServiceKey, identity.Environment, identity.ServiceNamespace);
}

internal sealed record BatchAuthorizationResult(bool SourceUnavailable, BatchInstances? Instances,
    DateTimeOffset ReceivedAt = default, StabilityOptions? Policy = null);

/// <summary>Acquires every service lock before any instance resolver can acquire global admission.</summary>
internal static class BatchAuthorization
{
    internal static ServiceKey[] Order(IEnumerable<ResourceIdentity> identities) => identities.Select(ServiceKey.From).Distinct()
        .OrderBy(x => x.Namespace, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal)
        .ThenBy(x => x.Environment, StringComparer.Ordinal).ToArray();

    internal static async Task<BatchAuthorizationResult> LockAsync(
        ServiceObservabilityDbContext db, IDbContextTransaction tx, Guid sourceId, IReadOnlyList<ServiceKey> keys,
        CancellationToken token, byte[]? version = null, StabilityOptions? defaults = null)
    {
        DbConnection connection = db.Database.GetDbConnection();
        DbTransaction transaction = tx.GetDbTransaction();
        if (keys.Count == 1 && version is { Length: 8 })
        {
            ServiceKey key = keys[0];
            LockedReceptionBinding single = await ServiceReceptionAuthorization.LockSingleBatchAsync(connection, transaction, sourceId,
                version, key.Name, key.Environment, key.Namespace, defaults is not null, token);
            return single.Status switch
            {
                ReceptionBindingStatus.SourceUnavailable => new(true, null),
                ReceptionBindingStatus.Ready => new(false, new BatchInstances(connection, transaction, sourceId,
                    single.Limits, new Dictionary<ServiceKey, ServiceReceptionBinding?>(1) { [key] = single.Binding }), single.ReceivedAt,
                    defaults is null ? null : StabilityPolicy.Resolve(defaults, single.StabilitySettingsJson)),
                _ => new(false, null)
            };
        }

        bool sourceAuthorized = await ServiceReceptionAuthorization.LockSourceAsync(connection, transaction, sourceId, version, token);
        if (!sourceAuthorized && version is not null) return new(true, null);
        Dictionary<ServiceKey, ServiceReceptionBinding?> bindings = new(keys.Count);
        foreach (ServiceKey key in keys)
            bindings[key] = sourceAuthorized
                ? await ServiceReceptionAuthorization.LockBindingAsync(connection, transaction, sourceId, key.Name, key.Environment, key.Namespace, token)
                : null;
        InstanceLimits limits = await ServiceInstanceResolver.LockLimitsAsync(connection, transaction, token);
        foreach (Guid id in bindings.Values.Where(x => x is not null).Select(x => x!.ServiceId).Distinct().Order())
            if (!await ServiceInstanceResolver.LockServiceAsync(connection, transaction, id, token)) return new(false, null);
        DateTimeOffset receivedAt = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        StabilityOptions? policy = defaults is null ? null : await StabilityPolicy.CurrentAsync(db, defaults, token);
        return new(false, new BatchInstances(connection, transaction, sourceId, limits, bindings), receivedAt, policy);
    }
}
