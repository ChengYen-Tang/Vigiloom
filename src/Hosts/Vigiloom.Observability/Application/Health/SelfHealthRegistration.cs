using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Finds or creates a push target for one trusted internal service instance.</summary>
internal sealed class SelfHealthRegistration(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    internal async Task<(Guid Id, DateTimeOffset? CreatedAt)?> GetTargetAsync(AuthenticatedSource source,
        SelfHealthReport report, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(report.InstanceId) || report.InstanceId.Length > 256) return null;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        byte[] instanceKey = ServiceInstanceResolver.EncodeInstanceId(report.InstanceId)!;
        IQueryable<Guid> approved = db.Services.Where(x => x.SourceId == source.SourceId && x.ServiceKey == report.ServiceName &&
            x.Environment == report.Environment && x.ServiceNamespaceBytes == Array.Empty<byte>() &&
            x.RevokedAt == null && x.ArchivedAt == null).Select(x => x.Id);
        // CommitPushAsync revalidates the source, service, instance and target under lock.
        // Only first admission needs the separate registration transaction.
        TargetLookup? known = await (from instance in db.Instances
                                     join registered in db.HealthTargets on instance.Id equals registered.InstanceId
                                     where approved.Contains(instance.ServiceId) && instance.SourceScopeId == source.SourceId &&
                                           instance.ExternalInstanceIdBytes == instanceKey && instance.RetiredAt == null
                                     orderby registered.RowId
                                     select new TargetLookup(registered.Id, registered.Mode)).FirstOrDefaultAsync(token);
        if (known is not null) return known.Mode == HealthCollectionMode.Push ? (known.Id, null) : null;
        Guid? knownServiceId = await approved.Select(id => (Guid?)id).SingleOrDefaultAsync(token);
        if (knownServiceId is null) return null;
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        // Follow instance retirement's lock order: source/service first, then the instance admission lock.
        if (await HealthTargetAdministration.LockServiceAsync(db, knownServiceId.Value, null, true, token) != HealthTargetStatus.Saved) return null;
        InstanceResolution resolved = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            source.SourceId, report.ServiceName, report.Environment, report.InstanceId, token);
        if (resolved is not { Status: InstanceResolutionStatus.Resolved, Service: not null, InstanceId: not null } ||
            resolved.Service.ServiceId != knownServiceId.Value) return null;
        Guid serviceId = resolved.Service.ServiceId;
        Guid instanceId = resolved.InstanceId.Value;
        if (await HealthTargetAdministration.LockServiceAsync(db, serviceId, instanceId, true, token) != HealthTargetStatus.Saved) return null;
        HealthTarget? existing = await db.HealthTargets.Where(x => x.ServiceId == serviceId && x.InstanceId == instanceId)
            .OrderBy(x => x.RowId).FirstOrDefaultAsync(token);
        if (existing is not null)
        {
            await transaction.CommitAsync(token);
            return existing.Mode == HealthCollectionMode.Push ? (existing.Id, null) : null;
        }
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        HealthTarget target = new(serviceId, instanceId, "", 30, 5, 1, 1, now, HealthCollectionMode.Push);
        target.SetEnabled(true, now);
        db.HealthTargets.Add(target);
        db.HealthSchedules.Add(new HealthSchedule(target.Id, true, now));
        db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 0, 0, now));
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return (target.Id, now);
    }

    private sealed record TargetLookup(Guid Id, HealthCollectionMode Mode);
}
