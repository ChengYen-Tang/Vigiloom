using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

/// <summary>Removes the instance data owned by Observability within the caller's deletion transaction.</summary>
internal static class ServiceInstanceDeletion
{
    internal static async Task<(InstanceChangeStatus Status, Guid[] HealthTargetIds)> ApplyAsync(ServiceObservabilityDbContext db,
        Guid serviceId, Guid instanceId, string version, Guid actor, IOperationAuditWriter<OperationAudit> audit, CancellationToken token)
    {
        System.Data.Common.DbTransaction? transaction = db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Instance deletion requires an active transaction.");
        if (serviceId.Version != 7 || instanceId.Version != 7 || actor == Guid.Empty)
            throw new ArgumentException("A service, instance and administrator are required.");
        byte[]? expected = new byte[8];
        if (version is null || !Convert.TryFromBase64String(version, expected, out int written) || written != expected.Length)
            return (InstanceChangeStatus.Conflict, []);
        if (await HealthTargetAdministration.LockServiceAsync(db, serviceId, null, false, token) != HealthTargetStatus.Saved)
            return (InstanceChangeStatus.NotFound, []);
        System.Data.Common.DbConnection? connection = db.Database.GetDbConnection();
        if (!await ServiceInstanceResolver.LockServiceAsync(connection, transaction, serviceId, token))
            return (InstanceChangeStatus.Busy, []);
        IQueryable<Domain.ServiceInstance> instance = db.Instances.Where(x => x.ServiceId == serviceId && x.Id == instanceId);
        byte[]? current = await instance.Select(x => x.Version).SingleOrDefaultAsync(token);
        if (current is null) return (InstanceChangeStatus.NotFound, []);
        if (!current.AsSpan().SequenceEqual(expected)) return (InstanceChangeStatus.Conflict, []);

        IQueryable<Domain.Health.HealthTarget> targets = db.HealthTargets.Where(x => x.ServiceId == serviceId && x.InstanceId == instanceId);
        Guid[] targetIds = await targets.Select(x => x.Id).ToArrayAsync(token);
        await db.HealthObservations.Where(x => targetIds.Contains(x.TargetId)).ExecuteDeleteAsync(token);
        await db.HealthStateIntervals.Where(x => targetIds.Contains(x.TargetId)).ExecuteDeleteAsync(token);
        await db.HealthSchedules.Where(x => targetIds.Contains(x.TargetId)).ExecuteDeleteAsync(token);
        await targets.ExecuteDeleteAsync(token);
        await db.IncidentEvidence.Where(x => x.ServiceId == serviceId && x.InstanceId == instanceId).ExecuteDeleteAsync(token);
        await db.StabilityMetrics.Where(x => x.ServiceId == serviceId && x.InstanceId == instanceId).ExecuteDeleteAsync(token);
        await db.StabilityMetricCursors.Where(x => x.ServiceId == serviceId && x.InstanceId == instanceId).ExecuteDeleteAsync(token);
        await RemoveTelemetryAsync(db, serviceId, instanceId, token);
        await instance.ExecuteDeleteAsync(token);
        DateTimeOffset at = await DiscoveryTransaction.NowAsync(db, token);
        await audit.AppendAsync(connection, transaction,
            new OperationAudit(actor, instanceId, at, new ServiceInstanceChanged(ServiceInstanceAction.Deleted, serviceId)), token);
        return (InstanceChangeStatus.Updated, targetIds);
    }

    private static Task RemoveTelemetryAsync(ServiceObservabilityDbContext db, Guid serviceId, Guid instanceId, CancellationToken token)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @logs TABLE (Id bigint PRIMARY KEY);
            DECLARE @traces TABLE (Id bigint PRIMARY KEY);
            DECLARE @metrics TABLE (Id bigint PRIMARY KEY);
            DECLARE @windows TABLE (Id bigint PRIMARY KEY);
            INSERT @logs SELECT DISTINCT ContextId FROM service.LogRecords WHERE ServiceId={serviceId} AND InstanceId={instanceId};
            INSERT @traces SELECT DISTINCT ContextId FROM service.TraceSpans WHERE ServiceId={serviceId} AND InstanceId={instanceId};
            INSERT @metrics SELECT DISTINCT ContextId FROM service.MetricPoints WHERE ServiceId={serviceId} AND InstanceId={instanceId};

            DECLARE @sampleTimes TABLE (OccurredAt datetimeoffset(7) PRIMARY KEY);
            INSERT @sampleTimes SELECT DISTINCT OccurredAt FROM service.MetricPoints
                WHERE ServiceId={serviceId} AND InstanceId={instanceId};
            INSERT @windows
                SELECT WindowRowId FROM service.MetricRollupSeries WHERE ServiceId={serviceId} AND InstanceId={instanceId}
                UNION
                SELECT w.RowId FROM @sampleTimes p JOIN service.MetricRollupWindows w ON w.ServiceId={serviceId}
                    AND w.WindowStart BETWEEN DATEADD(minute,-5,p.OccurredAt) AND p.OccurredAt
                OPTION (RECOMPILE);
            -- Readers use the window rowversion to validate paged results. Keep pruned windows
            -- as ingestion boundaries even when their last remaining series is removed.
            UPDATE w SET InputRevision = CASE WHEN w.RawPruned=1 THEN w.InputRevision ELSE w.InputRevision+1 END
            FROM service.MetricRollupWindows w JOIN @windows t ON t.Id=w.RowId;
            DELETE FROM service.MetricRollupSeries WHERE ServiceId={serviceId} AND InstanceId={instanceId};
            DELETE FROM service.MetricPoints WHERE ServiceId={serviceId} AND InstanceId={instanceId};
            DELETE w FROM service.MetricRollupWindows w JOIN @windows t ON t.Id=w.RowId
                WHERE w.RawPruned=0 AND NOT EXISTS (SELECT 1 FROM service.MetricRollupSeries s WHERE s.WindowRowId=w.RowId)
                  AND NOT EXISTS (SELECT 1 FROM service.MetricPoints p WHERE p.ServiceId=w.ServiceId
                                  AND p.OccurredAt BETWEEN w.WindowStart AND DATEADD(minute,5,w.WindowStart));
            DELETE FROM service.TraceSpans WHERE ServiceId={serviceId} AND InstanceId={instanceId};
            DELETE FROM service.LogRecords WHERE ServiceId={serviceId} AND InstanceId={instanceId};
            DELETE c FROM service.LogContexts c JOIN @logs t ON t.Id=c.RowId
                WHERE NOT EXISTS (SELECT 1 FROM service.LogRecords r WHERE r.ServiceId=c.ServiceId AND r.ContextId=c.RowId);
            DELETE c FROM service.TraceContexts c JOIN @traces t ON t.Id=c.RowId
                WHERE NOT EXISTS (SELECT 1 FROM service.TraceSpans r WHERE r.ServiceId=c.ServiceId AND r.ContextId=c.RowId);
            DELETE c FROM service.MetricContexts c JOIN @metrics t ON t.Id=c.RowId
                WHERE NOT EXISTS (SELECT 1 FROM service.MetricPoints r WHERE r.ServiceId=c.ServiceId AND r.ContextId=c.RowId);
            """, token);
}
