using System.Text;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Creates an application identity directly from administrator-provided details.</summary>
public sealed class ApplicationRegistration(IDbContextFactory<ResourcesDbContext> contexts, IApplicationSourceVerifier sources, ResourceWork outbox)
{
    public async Task<RegisterApplicationResult?> RegisterAsync(RegisterApplicationRequest request, CancellationToken token)
    {
        if (request.ActorId == Guid.Empty) throw new ArgumentException("An administrator is required.");
        ApplicationService? proposed = new(request.SourceId, request.ServiceKey, request.Environment,
            request.DisplayName, request.ServiceNamespace, DateTimeOffset.UnixEpoch);
        if (!(await sources.GetAsync(proposed.SourceId, token)).Active) return null;
        byte[] namespaceBytes = Encoding.Unicode.GetBytes(proposed.ServiceNamespace);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await ApplicationDiscovery.LockAsync(db, transaction, token);
        ApplicationService? existing = await db.ApplicationServices.AsNoTracking().SingleOrDefaultAsync(s => s.SourceId == proposed.SourceId &&
            s.ServiceNamespaceBytes == namespaceBytes && s.ServiceKey == proposed.ServiceKey && s.Environment == proposed.Environment, token);
        if (existing is not null) return existing.RevokedAt is null && existing.ArchivedAt is null
            ? new(existing.Id, false) : null;

        DateTimeOffset now = await ApplicationDiscovery.DatabaseTimeAsync(db, token);
        ApplicationService service = new(proposed.SourceId, proposed.ServiceKey, proposed.Environment,
            proposed.DisplayName, proposed.ServiceNamespace, now);
        ApplicationCandidate? candidate = await db.ApplicationCandidates.SingleOrDefaultAsync(c => c.SourceId == proposed.SourceId &&
            c.ServiceNamespaceBytes == namespaceBytes && c.ServiceKey == proposed.ServiceKey && c.Environment == proposed.Environment, token);
        if (candidate is not null) db.ApplicationCandidates.Remove(candidate);
        db.ApplicationServices.Add(service);
        await db.SaveChangesAsync(token);
        await outbox.PublishAsync(db, new ApplicationApproved(service.Id, service.SourceId, service.ServiceKey, service.Environment,
            service.DisplayName, service.ServiceNamespace, service.ApprovedAt, service.Version), token);
        await outbox.PublishAsync(db, new ApplicationApprovalAudit(request.ActorId, service.Id, service.SourceId, now), token);
        await transaction.CommitAsync(token);
        return new(service.Id, true);
    }
}
