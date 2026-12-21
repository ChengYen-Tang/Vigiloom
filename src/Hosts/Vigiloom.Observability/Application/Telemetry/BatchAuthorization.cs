using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using System.Text.Json;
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

    internal static async Task<ExportResult?> ObserveAsync(ICandidateObserver candidates, Guid sourceId, byte[]? version,
        ServiceKey[] keys, CancellationToken token)
    {
        foreach (ServiceKey key in keys)
        {
            CandidateObservation observation = version is null
                ? await candidates.ObserveAsync(sourceId, key.Name, key.Environment, key.Name, token, key.Namespace)
                : await candidates.ObserveAsync(new AuthenticatedSource(sourceId, version), key.Name, key.Environment, key.Name, token, key.Namespace);
            if (observation is CandidateObservation.Busy or CandidateObservation.CapacityReached)
                return new(ExportStatus.Retry, 0, TimeSpan.FromMinutes(1));
            if (observation is CandidateObservation.SourceUnavailable) return new(ExportStatus.Unauthorized, 0);
        }
        return null;
    }

    internal static async Task<BatchAuthorizationResult> LockAsync(
        ServiceObservabilityDbContext db, IDbContextTransaction tx, Guid? trustedSource, IReadOnlyList<ServiceKey> keys,
        CancellationToken token, byte[]? version = null, StabilityOptions? defaults = null)
    {
        DbConnection connection = db.Database.GetDbConnection();
        DbTransaction transaction = tx.GetDbTransaction();
        if (trustedSource is Guid sourceId && keys.Count == 1 && version is { Length: 8 })
        {
            ServiceKey key = keys[0];
            LockedReceptionBinding single = await ServiceReceptionAuthorization.LockSingleBatchAsync(connection, transaction, sourceId,
                version, key.Name, key.Environment, key.Namespace, defaults is not null, token);
            return single.Status switch
            {
                ReceptionBindingStatus.SourceUnavailable => new(true, null),
                ReceptionBindingStatus.Ready => new(false, new BatchInstances(connection, transaction,
                    single.Limits, new Dictionary<ServiceKey, ServiceReceptionBinding?>(1) { [key] = single.Binding }), single.ReceivedAt,
                    defaults is null ? null : StabilityPolicy.Resolve(defaults, single.StabilitySettingsJson)),
                _ => new(false, null)
            };
        }

        Dictionary<ServiceKey, ServiceReceptionBinding?> bindings;
        if (trustedSource is Guid id)
        {
            bool active = await ServiceReceptionAuthorization.LockSourceAsync(connection, transaction, id, version, token);
            if (!active && version is not null) return new(true, null);
            bindings = new(keys.Count);
            foreach (ServiceKey key in keys)
                bindings[key] = active
                    ? await ServiceReceptionAuthorization.LockBindingAsync(connection, transaction, id, key.Name, key.Environment, key.Namespace, token)
                    : null;
        }
        else
        {
            bindings = await ExternalBindingsAsync(db, keys, token);
        }
        InstanceLimits limits = await ServiceInstanceResolver.LockLimitsAsync(connection, transaction, token);
        foreach (Guid serviceId in bindings.Values.Where(x => x is not null).Select(x => x!.ServiceId).Distinct().Order())
            if (!await ServiceInstanceResolver.LockServiceAsync(connection, transaction, serviceId, token)) return new(false, null);
        DateTimeOffset receivedAt = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        StabilityOptions? policy = defaults is null ? null : await StabilityPolicy.CurrentAsync(db, defaults, token);
        return new(false, new BatchInstances(connection, transaction, limits, bindings), receivedAt, policy);
    }

    private sealed record Match(string Name, string Environment, string Namespace, Guid ServiceId, DateTimeOffset ApprovedAt, Guid SourceId);

    // A Collector can send several applications in one request. Resolve all identities in the
    // write transaction. Never infer Self or choose arbitrarily between duplicate registrations.
    private static async Task<Dictionary<ServiceKey, ServiceReceptionBinding?>> ExternalBindingsAsync(
        ServiceObservabilityDbContext db, IReadOnlyList<ServiceKey> keys, CancellationToken token)
    {
        Dictionary<ServiceKey, ServiceReceptionBinding?> bindings = keys.ToDictionary(key => key, _ => (ServiceReceptionBinding?)null);
        string json = JsonSerializer.Serialize(keys);
        List<Match> matches = await db.Database.SqlQuery<Match>($"""
            SELECT k.[Name], k.[Environment], k.[Namespace], s.Id AS ServiceId, s.ApprovedAt, s.SourceId
            FROM OPENJSON({json}) WITH ([Name] nvarchar(128), [Environment] nvarchar(64), [Namespace] nvarchar(128)) k
            JOIN [service].[Services] s WITH (HOLDLOCK)
              ON s.ServiceKey = k.[Name] COLLATE Latin1_General_100_BIN2
             AND s.Environment = k.[Environment] COLLATE Latin1_General_100_BIN2
             AND s.ServiceNamespaceBytes = CONVERT(varbinary(256), k.[Namespace])
            JOIN [service].[Sources] src WITH (HOLDLOCK) ON src.Id = s.SourceId
            WHERE src.IsSelf = 0 AND src.RevokedAt IS NULL AND s.RevokedAt IS NULL AND s.ArchivedAt IS NULL
            """).ToListAsync(token);
        foreach (IGrouping<ServiceKey, Match> group in matches.GroupBy(x => new ServiceKey(x.Name, x.Environment, x.Namespace)))
        {
            if (group.Count() != 1) continue;
            Match match = group.First();
            bindings[group.Key] = new(match.ServiceId, match.ApprovedAt, match.SourceId);
        }
        return bindings;
    }
}
