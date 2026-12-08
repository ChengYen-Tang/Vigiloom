using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

public enum ServiceCollectionStatus { Updated, NotFound, Conflict, SourceUnavailable }

public sealed class ServiceCollectionAdministration(IDbContextFactory<ServiceObservabilityDbContext> contexts,
    IOperationAuditWriter<OperationAudit> audit, IEnumerable<IHealthTransitionSink>? transitions = null)
{
    /// <summary>Stops or explicitly resumes one service without changing its publication setting.</summary>
    public async Task<ServiceCollectionStatus> SetStoppedAsync(Guid serviceId, string version, bool stopped, Guid actor, CancellationToken token)
    {
        if (serviceId.Version != 7 || actor == Guid.Empty) throw new ArgumentException("A service and administrator are required.");
        byte[] expected;
        try { expected = Convert.FromBase64String(version ?? ""); }
        catch (FormatException) { return ServiceCollectionStatus.Conflict; }
        if (expected.Length != 8) return ServiceCollectionStatus.Conflict;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        Guid? sourceId = await db.Services.AsNoTracking().Where(x => x.Id == serviceId).Select(x => (Guid?)x.SourceId).SingleOrDefaultAsync(token);
        if (sourceId is null) return ServiceCollectionStatus.NotFound;
        // Reception and source revocation lock source before service; hold both until commit.
        Domain.ServiceSource? source = await db.Sources.FromSqlInterpolated($"SELECT * FROM [service].[Sources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceId.Value}")
            .SingleOrDefaultAsync(token);
        Domain.MonitoredService? service = await db.Services.FromSqlInterpolated($"SELECT * FROM [service].[Services] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {serviceId}")
            .SingleOrDefaultAsync(token);
        if (service is null || source is null) return ServiceCollectionStatus.NotFound;
        if (service.ArchivedAt is not null || !service.Version.AsSpan().SequenceEqual(expected) || (service.RevokedAt is not null) == stopped) return ServiceCollectionStatus.Conflict;
        if (!stopped && source.RevokedAt is not null) return ServiceCollectionStatus.SourceUnavailable;
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        await HealthInvalidation.ServiceAsync(db, serviceId, now, token, transitions);
        if (stopped) service.Revoke(now); else service.Resume(now);
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
            new OperationAudit(actor, serviceId, now, new ServiceCollectionChanged(stopped ? ServiceCollectionAction.Stopped : ServiceCollectionAction.Resumed)), token);
        await tx.CommitAsync(token);
        return ServiceCollectionStatus.Updated;
    }

    /// <summary>Archives a service and revokes publication atomically; restoration leaves collection stopped and publication private.</summary>
    public async Task<ServiceCollectionStatus> SetArchivedAsync(Guid serviceId, string version, bool archived, Guid actor, CancellationToken token)
    {
        if (serviceId.Version != 7 || actor == Guid.Empty) throw new ArgumentException("A service and administrator are required.");
        byte[] expected;
        try { expected = Convert.FromBase64String(version ?? ""); }
        catch (FormatException) { return ServiceCollectionStatus.Conflict; }
        if (expected.Length != 8) return ServiceCollectionStatus.Conflict;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        Domain.MonitoredService? service = await HealthPublicationCoordinator.LockServiceAsync(db, serviceId, token);
        if (service is null) return ServiceCollectionStatus.NotFound;
        if (!service.Version.AsSpan().SequenceEqual(expected) || (service.ArchivedAt is not null) == archived)
            return ServiceCollectionStatus.Conflict;
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        await HealthInvalidation.ServiceAsync(db, serviceId, now, token, transitions);
        if (archived) service.Archive(now); else service.Restore(now);
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
            new OperationAudit(actor, serviceId, now, new ServiceCollectionChanged(archived ? ServiceCollectionAction.Archived : ServiceCollectionAction.Restored)), token);
        await tx.CommitAsync(token);
        return ServiceCollectionStatus.Updated;
    }
}
