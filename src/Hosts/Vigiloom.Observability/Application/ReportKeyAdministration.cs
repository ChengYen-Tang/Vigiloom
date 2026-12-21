using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

/// <summary>Rotates the reporting key of one application and writes an audit event in the same transaction.</summary>
public sealed class ReportKeyAdministration(IDbContextFactory<ServiceObservabilityDbContext> contexts, IOperationAuditWriter<OperationAudit> audit,
    IEnumerable<IHealthTransitionSink>? transitions = null)
{
    public async Task<ReportKeyRotationResult> RotateAsync(Guid serviceId, byte[] expectedVersion, Guid actorId, CancellationToken token)
    {
        if (serviceId.Version != 7 || actorId == Guid.Empty || expectedVersion is not { Length: 8 })
            throw new ArgumentException("A service, its current version and an administrator are required.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Domain.MonitoredService? service = await db.Services.FromSql($"SELECT * FROM [service].[Services] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {serviceId}")
            .SingleOrDefaultAsync(token);
        if (service is null || service.IsSelf) return new(ReportKeyRotationStatus.NotFound);
        if (service.RevokedAt is not null) return new(ReportKeyRotationStatus.Revoked);
        if (!service.Version.AsSpan().SequenceEqual(expectedVersion)) return new(ReportKeyRotationStatus.Conflict);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        await HealthInvalidation.ServiceAsync(db, serviceId, now, token, transitions);
        Guid keyId = Guid.CreateVersion7();
        (byte[] verifier, string credential) = ReportCredentials.CreateFor(keyId);
        service.SetReportKey(keyId, verifier, now);
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actorId, service.Id, now, new ServiceCollectionChanged(ServiceCollectionAction.ReportKeyRotated)), token);
        await transaction.CommitAsync(token);
        return new(ReportKeyRotationStatus.Rotated, credential);
    }
}
