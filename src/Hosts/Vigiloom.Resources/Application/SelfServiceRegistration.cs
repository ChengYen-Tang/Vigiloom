using System.Text;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Registers known platform services through the trusted internal endpoint.</summary>
public sealed class SelfServiceRegistration(IDbContextFactory<ResourcesDbContext> contexts, IApplicationSourceVerifier sources, ResourceWork outbox)
{
    internal const string GroupName = "Self";

    private static readonly HashSet<string> KnownServices =
    [
        with(StringComparer.Ordinal),
        "Vigiloom.Web", "Vigiloom.Gateway", "Vigiloom.Identity", "Vigiloom.Resources", "Vigiloom.Mcp",
        "Vigiloom.Network", "Vigiloom.Host", "Vigiloom.Observability", "Vigiloom.Security", "Vigiloom.Operations", "Vigiloom.Messaging"
    ];

    public async Task<Guid?> RegisterAsync(ApplicationObservation observation, CancellationToken token)
    {
        if (!KnownServices.Contains(observation.ServiceKey) || !(await sources.GetAsync(observation.SourceId, token)).Active)
            return null;

        ApplicationCandidate proposed = new(observation.SourceId, observation.ServiceKey, observation.Environment,
            observation.DisplayName, observation.ServiceNamespace, DateTimeOffset.UnixEpoch);
        byte[] namespaceBytes = Encoding.Unicode.GetBytes(proposed.ServiceNamespace);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        // Routine heartbeats need no global discovery lock if registration is already complete.
        IQueryable<ApplicationService> services = db.ApplicationServices.Where(s => s.SourceId == proposed.SourceId &&
            s.ServiceNamespaceBytes == namespaceBytes && s.ServiceKey == proposed.ServiceKey && s.Environment == proposed.Environment);
        IQueryable<ApplicationCandidate> candidates = db.ApplicationCandidates.Where(c => c.SourceId == proposed.SourceId &&
            c.ServiceNamespaceBytes == namespaceBytes && c.ServiceKey == proposed.ServiceKey && c.Environment == proposed.Environment);
        Guid? registered = await (from active in services
                                 join membership in db.ServiceGroups on active.Id equals membership.ServiceId
                                 join self in db.Groups on membership.GroupId equals self.Id
                                 where self.Name == GroupName && active.RevokedAt == null && active.ArchivedAt == null &&
                                       !candidates.Any()
                                 select (Guid?)active.Id).SingleOrDefaultAsync(token);
        if (registered is not null) return registered;

        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await ApplicationDiscovery.LockAsync(db, transaction, token);
        ApplicationService? service = await services.SingleOrDefaultAsync(token);
        if (service is { RevokedAt: not null } or { ArchivedAt: not null }) return null;
        DateTimeOffset now = await ApplicationDiscovery.DatabaseTimeAsync(db, token);
        bool created = service is null;
        if (created)
        {
            service = new ApplicationService(proposed.SourceId, proposed.ServiceKey, proposed.Environment, proposed.DisplayName, proposed.ServiceNamespace, now);
            db.ApplicationServices.Add(service);
        }
        Group? group = await db.Groups.SingleOrDefaultAsync(g => g.Name == GroupName, token);
        if (group is null)
        {
            group = new Group(GroupName, now);
            db.Groups.Add(group);
        }
        if (!await db.ServiceGroups.AnyAsync(m => m.GroupId == group.Id && m.ServiceId == service!.Id, token))
            db.ServiceGroups.Add(new ServiceGroup(group.Id, service!.Id));
        ApplicationCandidate? candidate = await candidates.SingleOrDefaultAsync(token);
        if (candidate is not null) db.ApplicationCandidates.Remove(candidate);
        await db.SaveChangesAsync(token);
        if (created)
        {

            await outbox.PublishAsync(db, new ApplicationApproved(service!.Id, service.SourceId, service.ServiceKey, service.Environment,
                service.DisplayName, service.ServiceNamespace, service.ApprovedAt, service.Version), token);
            await db.Database.CurrentTransaction!.CommitAsync(token);
        }
        else await transaction.CommitAsync(token);
        return service!.Id;
    }
}
