using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

internal static class ApplicationDeletion
{
    internal static async Task ApplyAsync(IDbContextFactory<ServiceObservabilityDbContext> contexts, EventOutbox events,
        Guid serviceId, CancellationToken token)
    {
        if (serviceId.Version != 7) throw new ArgumentException("Invalid application.", nameof(serviceId));
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Domain.MonitoredService? service = await HealthPublicationCoordinator.LockServiceAsync(db, serviceId, token);
        if (service is null) return;
        if (!await ServiceInstanceResolver.LockServiceAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), serviceId, token))
            throw new InvalidOperationException("Application instances are busy.");

        Guid[] instances = await db.Instances.Where(x => x.ServiceId == serviceId).Select(x => x.Id).ToArrayAsync(token);
        Guid[] targets = await db.HealthTargets.Where(x => x.ServiceId == serviceId).Select(x => x.Id).ToArrayAsync(token);
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @service uniqueidentifier = {serviceId};
            DELETE o FROM service.HealthObservations o JOIN service.HealthTargets t ON t.Id=o.TargetId WHERE t.ServiceId=@service;
            DELETE i FROM service.HealthStateIntervals i JOIN service.HealthTargets t ON t.Id=i.TargetId WHERE t.ServiceId=@service;
            DELETE s FROM service.HealthSchedules s JOIN service.HealthTargets t ON t.Id=s.TargetId WHERE t.ServiceId=@service;
            DELETE FROM service.HealthTargets WHERE ServiceId=@service;
            DELETE FROM service.IncidentEvidence WHERE ServiceId=@service;
            DELETE FROM service.StabilityMetricCursors WHERE ServiceId=@service;
            DELETE FROM service.StabilityMetrics WHERE ServiceId=@service;
            DELETE FROM service.StabilityServiceStates WHERE ServiceId=@service;
            DELETE FROM service.MetricRollupSeries WHERE ServiceId=@service;
            DELETE FROM service.MetricRollupWindows WHERE ServiceId=@service;
            DELETE FROM service.MetricPoints WHERE ServiceId=@service;
            DELETE FROM service.MetricContexts WHERE ServiceId=@service;
            DELETE FROM service.TraceSpans WHERE ServiceId=@service;
            DELETE FROM service.TraceContexts WHERE ServiceId=@service;
            DELETE FROM service.LogRecords WHERE ServiceId=@service;
            DELETE FROM service.LogContexts WHERE ServiceId=@service;
            DELETE FROM service.Instances WHERE ServiceId=@service;
            DELETE FROM service.Services WHERE Id=@service;
            """, token);
        if (service.CandidateId is Guid candidate)
            await db.Candidates.Where(x => x.Id == candidate).ExecuteDeleteAsync(token);
        ApplicationHistoryDeleted removed = new(serviceId, instances, targets);
        await events.WriteAsync(new ServiceEvent(Guid.CreateVersion7(), nameof(ApplicationHistoryDeleted),
            JsonSerializer.Serialize(removed)), db, token);
        await transaction.CommitAsync(token);
    }
}
