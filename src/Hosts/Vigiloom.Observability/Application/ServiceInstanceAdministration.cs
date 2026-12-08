using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Text.Json;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Domain.Health;

namespace Vigiloom.Observability.Application;

public sealed class ServiceInstanceAdministration(IDbContextFactory<ServiceObservabilityDbContext> contexts,
    IOperationAuditWriter<OperationAudit> audit, IEnumerable<IHealthTransitionSink>? transitions = null)
{
    public async Task<IReadOnlyList<ManagedServiceSummary>> ListServicesAsync(int page, CancellationToken token)
    {
        if (page is < 1 or > 1000) throw new ArgumentException("A valid page is required.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var rows = await (from service in db.Services.AsNoTracking()
                          join source in db.Sources.AsNoTracking() on service.SourceId equals source.Id
                          orderby service.RowId
                          select new { service.Id, service.DisplayName, service.Environment, service.SourceId, service.RevokedAt, service.ArchivedAt, service.Version, SourceName = source.Name })
            .Skip((page - 1) * 50).Take(50).ToArrayAsync(token);
        return rows.Select(x => new ManagedServiceSummary(x.Id, x.DisplayName, x.Environment, x.SourceId, x.RevokedAt, Convert.ToBase64String(x.Version), x.SourceName, x.ArchivedAt)).ToArray();
    }

    public async Task<ManagedServiceSummary?> GetServiceAsync(Guid serviceId, CancellationToken token)
    {
        if (serviceId.Version != 7) return null;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var row = await (from service in db.Services.AsNoTracking()
                         join source in db.Sources.AsNoTracking() on service.SourceId equals source.Id
                         where service.Id == serviceId
                         select new { service.Id, service.DisplayName, service.Environment, service.SourceId, service.RevokedAt, service.ArchivedAt, service.Version, SourceName = source.Name }).SingleOrDefaultAsync(token);
        return row is null ? null : new(row.Id, row.DisplayName, row.Environment, row.SourceId, row.RevokedAt, Convert.ToBase64String(row.Version), row.SourceName, row.ArchivedAt);
    }

    public async Task<IReadOnlyList<ServiceInstanceSummary>> GetInstancesAsync(Guid serviceId, IReadOnlyCollection<Guid> ids, CancellationToken token)
    {
        if (serviceId.Version != 7 || ids.Count > 51) throw new ArgumentException("A valid service and at most 51 instances are required.");
        if (ids.Count == 0) return [];
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var rows = await db.Instances.AsNoTracking().Where(x => x.ServiceId == serviceId && ids.Contains(x.Id))
            .Select(x => new { x.Id, x.ServiceId, x.ExternalInstanceId, x.CreatedAt, x.RetiredAt, x.Version }).ToArrayAsync(token);
        return rows.Select(x => new ServiceInstanceSummary(x.Id, x.ServiceId, x.ExternalInstanceId,
            x.CreatedAt, x.RetiredAt, Convert.ToBase64String(x.Version))).ToArray();
    }

    /// <summary>Returns instance identifiers for a service, including retired instances referenced by historical links.</summary>
    public async Task<Guid[]> GetInstanceIdsAsync(Guid serviceId, CancellationToken token)
    {
        if (serviceId.Version != 7) throw new ArgumentException("A valid service is required.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Instances.AsNoTracking().Where(instance => instance.ServiceId == serviceId)
            .Select(instance => instance.Id).ToArrayAsync(token);
    }

    public async Task<IReadOnlyList<ServiceInstanceSummary>> ListAsync(Guid serviceId, int page, CancellationToken token)
    {
        if (serviceId.Version != 7 || page is < 1 or > 1000) throw new ArgumentException("A valid service and page are required.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var rows = await db.Instances.AsNoTracking().Where(x => x.ServiceId == serviceId)
            .OrderBy(x => x.RowId).Skip((page - 1) * 50).Take(50)
            .Select(x => new { x.Id, x.ServiceId, x.ExternalInstanceId, x.CreatedAt, x.RetiredAt, x.Version }).ToArrayAsync(token);
        IReadOnlyDictionary<Guid, ServiceHealthState>? states = (await new HealthStatusReader(contexts).ReadManyAsync([serviceId], token)).GetValueOrDefault(serviceId)?.InstanceStates;
        return rows.Select(x => new ServiceInstanceSummary(x.Id, x.ServiceId, x.ExternalInstanceId,
            x.CreatedAt, x.RetiredAt, Convert.ToBase64String(x.Version),
            states is not null && states.TryGetValue(x.Id, out ServiceHealthState state) ? state : null)).ToArray();
    }

    internal async Task<InstanceChangeStatus> DeleteAsync(Guid serviceId, Guid instanceId, string version, Guid actor,
        EventOutbox events, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        (InstanceChangeStatus result, Guid[] targets) = await ServiceInstanceDeletion.ApplyAsync(db, serviceId, instanceId, version, actor, audit, token);
        if (result != InstanceChangeStatus.Updated) return result;
        ServiceInstanceDeleted deleted = new(serviceId, instanceId) { HealthTargetIds = targets };
        await events.WriteAsync(new ServiceEvent(Guid.CreateVersion7(), nameof(ServiceInstanceDeleted),
            JsonSerializer.Serialize(deleted)), db, token);
        await transaction.CommitAsync(token);
        return result;
    }

    public async Task<InstanceChangeStatus> SetRetiredAsync(Guid instanceId, string version, bool retired, Guid actor, CancellationToken token)
    {
        if (instanceId.Version != 7 || actor == Guid.Empty) throw new ArgumentException("An instance and administrator are required.");
        byte[] expected;
        try { expected = Convert.FromBase64String(version ?? ""); }
        catch (FormatException) { return InstanceChangeStatus.Conflict; }
        if (expected.Length != 8) return InstanceChangeStatus.Conflict;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        Guid? serviceId = await db.Instances.AsNoTracking().Where(x => x.Id == instanceId).Select(x => (Guid?)x.ServiceId).SingleOrDefaultAsync(token);
        if (serviceId is null) return InstanceChangeStatus.NotFound;
        if (await HealthTargetAdministration.LockServiceAsync(db, serviceId.Value, null, false, token) != HealthTargetStatus.Saved)
            return InstanceChangeStatus.NotFound;
        if (!await ServiceInstanceResolver.LockServiceAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), serviceId.Value, token))
            return InstanceChangeStatus.Busy;
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        int affected;
        try
        {
            affected = await db.Instances.Where(x => x.Id == instanceId && x.Version == expected && (retired ? x.RetiredAt == null : x.RetiredAt != null))
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.RetiredAt, retired ? now : (DateTimeOffset?)null).SetProperty(y => y.UpdatedAt, now), token);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { return InstanceChangeStatus.Conflict; }
        if (affected == 0) return InstanceChangeStatus.Conflict;
        await HealthInvalidation.InstanceAsync(db, serviceId.Value, instanceId, now, token, transitions);
        await db.SaveChangesAsync(token);
        Domain.MonitoredService service = db.Services.Local.Single(x => x.Id == serviceId.Value);
        Domain.ServiceSource source = db.Sources.Local.Single(x => x.Id == service.SourceId);
        if (source.IsSelf) await MarkSelfInstanceAsync(db, service, instanceId, retired, now, token);
        await audit.AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
            new OperationAudit(actor, instanceId, now, new ServiceInstanceChanged(retired ? ServiceInstanceAction.Retired : ServiceInstanceAction.Restored, serviceId.Value)), token);
        await tx.CommitAsync(token);
        return InstanceChangeStatus.Updated;
    }

    private async Task MarkSelfInstanceAsync(ServiceObservabilityDbContext db, Domain.MonitoredService service,
        Guid instanceId, bool retired, DateTimeOffset at, CancellationToken token)
    {
        HealthTarget[] targets = await db.HealthTargets.Where(x => x.ServiceId == service.Id && x.InstanceId == instanceId).ToArrayAsync(token);
        foreach (HealthTarget? target in targets)
        {
            DateTimeOffset boundary = at;
            if (target.Enabled)
            {
                HealthStateInterval interval = await db.HealthStateIntervals.SingleAsync(x => x.TargetId == target.Id && x.EndedAt == null, token);
                boundary = at < interval.StartedAt ? interval.StartedAt : at;
                interval.Close(boundary);
                db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, retired ? (byte)4 : (byte)0, 9, boundary));
            }
            if (!retired || transitions is null) continue;
            HealthSchedule? schedule = await db.HealthSchedules.SingleAsync(x => x.TargetId == target.Id, token);
            schedule.AdvanceGeneration();
            HealthTransition transition = new(target.Id, service.Id, instanceId, schedule.Generation,
                ServiceHealthState.Unknown, boundary, service.DisplayName, service.Environment, schedule.LastTransitionGeneration, InstanceRetired: true);
            foreach (IHealthTransitionSink? sink in transitions)
                await sink.RecordAsync(transition, db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(), token);
            schedule.LastTransitionGeneration = schedule.Generation;
        }
        await db.SaveChangesAsync(token);
    }
}
