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
        if (request.SourceId is Guid sourceId && (sourceId.Version != 7 ||
            await sources.GetAsync(sourceId, token) is not { Active: true, IsSelf: false })) return null;
        ApplicationService proposed = new(request.SourceId ?? Guid.CreateVersion7(), request.ServiceKey, request.Environment,
            request.DisplayName, request.ServiceNamespace, DateTimeOffset.UnixEpoch);
        byte[] namespaceBytes = Encoding.Unicode.GetBytes(proposed.ServiceNamespace);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await ApplicationDiscovery.LockAsync(db, transaction, token);
        // External OTLP identifies applications by these three fields, regardless of the Collector.
        ApplicationService[] matches = await db.ApplicationServices.AsNoTracking().Where(s =>
            s.ServiceNamespaceBytes == namespaceBytes && s.ServiceKey == proposed.ServiceKey && s.Environment == proposed.Environment)
            .Take(2).ToArrayAsync(token);
        if (matches.Length > 0)
        {
            ApplicationService existing = matches[0];
            if (matches.Length > 1 || existing.RevokedAt is not null || existing.ArchivedAt is not null ||
                request.SourceId.HasValue && request.SourceId != existing.SourceId) return null;
            if (request.SourceId is null && await sources.GetAsync(existing.SourceId, token) is not { Active: true, IsSelf: false })
                return null;
            return new(existing.Id, false);
        }

        DateTimeOffset now = await ApplicationDiscovery.DatabaseTimeAsync(db, token);
        ApplicationService service = new(proposed.SourceId, proposed.ServiceKey, proposed.Environment,
            proposed.DisplayName, proposed.ServiceNamespace, now);
        ApplicationCandidate? candidate = await db.ApplicationCandidates.SingleOrDefaultAsync(c => c.SourceId == proposed.SourceId &&
            c.ServiceNamespaceBytes == namespaceBytes && c.ServiceKey == proposed.ServiceKey && c.Environment == proposed.Environment, token);
        if (candidate is not null) db.ApplicationCandidates.Remove(candidate);
        db.ApplicationServices.Add(service);
        await db.SaveChangesAsync(token);
        await outbox.PublishAsync(db, new ApplicationApproved(service.Id, service.SourceId, service.ServiceKey, service.Environment,
            service.DisplayName, service.ServiceNamespace, service.ApprovedAt, service.Version, CreateSource: request.SourceId is null), token);
        await outbox.PublishAsync(db, new ApplicationApprovalAudit(request.ActorId, service.Id, service.SourceId, now), token);
        await transaction.CommitAsync(token);
        return new(service.Id, true);
    }
}
