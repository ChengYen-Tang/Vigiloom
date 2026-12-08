using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

/// <summary>Manages source credentials and writes an audit event in the same transaction.</summary>
public sealed class SourceAdministration(IDbContextFactory<ServiceObservabilityDbContext> contexts, IOperationAuditWriter<OperationAudit> audit,
    IEnumerable<IHealthTransitionSink>? transitions = null)
{
    public async Task<SourceCredentialIssue> IssueAsync(string name, Guid actorId, CancellationToken token)
    {
        if (actorId == Guid.Empty) throw new ArgumentException("An administrator is required.", nameof(actorId));
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        (Domain.ServiceSource source, string credential) = SourceCredentials.Create(name, now);
        db.Sources.Add(source);
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actorId, source.Id, now, new ServiceSourceChanged(ServiceSourceAction.Issued)), token);
        await transaction.CommitAsync(token);
        return new(source.Id, credential);
    }

    public async Task<bool> RevokeAsync(Guid sourceId, Guid actorId, CancellationToken token)
    {
        if (sourceId.Version != 7 || actorId == Guid.Empty) throw new ArgumentException("A source and administrator are required.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Domain.ServiceSource? source = await db.Sources.FromSqlInterpolated($"SELECT * FROM [service].[Sources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceId}")
            .SingleOrDefaultAsync(token);
        if (source is null) return false;
        if (source.RevokedAt is not null) return true;
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        await InvalidateHealthAsync(db, sourceId, now, token);
        source.Revoke(now);
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actorId, source.Id, now, new ServiceSourceChanged(ServiceSourceAction.Revoked)), token);
        await transaction.CommitAsync(token);
        return true;
    }

    public async Task<IReadOnlyList<ServiceSourceSummary>> ListAsync(int page, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(page, 200);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var rows = await db.Sources.AsNoTracking().OrderByDescending(x => x.RowId).Skip((page - 1) * 50).Take(50)
            .Select(x => new { x.Id, x.Name, x.CreatedAt, x.RevokedAt, x.Version }).ToArrayAsync(token);
        return rows.Select(x => new ServiceSourceSummary(x.Id, x.Name, x.CreatedAt, x.RevokedAt, Convert.ToBase64String(x.Version))).ToArray();
    }

    /// <summary>Atomically changes one source credential and audits the action; old versions cease authorizing new transactions.</summary>
    public async Task<SourceRotationResult> RotateAsync(Guid sourceId, byte[] expectedVersion, Guid actorId, CancellationToken token)
    {
        if (sourceId.Version != 7 || actorId == Guid.Empty || expectedVersion is not { Length: 8 })
            throw new ArgumentException("A source, its current version and an administrator are required.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Domain.ServiceSource? source = await db.Sources.FromSqlInterpolated($"SELECT * FROM [service].[Sources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceId}")
            .SingleOrDefaultAsync(token);
        if (source is null) return new(SourceRotationStatus.NotFound);
        if (source.RevokedAt is not null) return new(SourceRotationStatus.Revoked);
        if (!source.Version.AsSpan().SequenceEqual(expectedVersion)) return new(SourceRotationStatus.Conflict);
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        await InvalidateHealthAsync(db, sourceId, now, token);
        (byte[] verifier, string credential) = SourceCredentials.CreateFor(source.Id);
        source.ReplaceVerifier(verifier, now);
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actorId, source.Id, now, new ServiceSourceChanged(ServiceSourceAction.CredentialRotated)), token);
        await transaction.CommitAsync(token);
        return new(SourceRotationStatus.Rotated, credential);
    }

    private async Task InvalidateHealthAsync(ServiceObservabilityDbContext db, Guid sourceId, DateTimeOffset now, CancellationToken token)
    {
        Guid[] serviceIds = await db.Services.AsNoTracking().Where(x => x.SourceId == sourceId)
            .OrderBy(x => x.RowId).Select(x => x.Id).ToArrayAsync(token);
        foreach (Guid serviceId in serviceIds) await HealthInvalidation.ServiceAsync(db, serviceId, now, token, transitions);
    }
}
