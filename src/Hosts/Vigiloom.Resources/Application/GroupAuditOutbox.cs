using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class GroupAuditOutbox(ResourceWork outbox)
{
    public async Task CommitAsync(ResourcesDbContext db, OperationAudit audit, CancellationToken token, PublicationChanged? publication = null)
    {
        await AppendAsync(db, audit, token);
        if (publication is not null)
            await outbox.PublishAsync(db, new PublicationSettingAudit(audit.ActorId, audit.ResourceId, audit.OccurredAt,
                publication.ResourceKind, publication.PreviousPublic, publication.CurrentPublic, publication.NameChanged,
                publication.TemplateChanged, publication.PolicyChanged), token);
        await db.Database.CurrentTransaction!.CommitAsync(token);
    }

    public async Task AppendAsync(ResourcesDbContext db, OperationAudit audit, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null || audit.Details is not GroupChanged group)
            throw new InvalidOperationException("A group transaction and group audit are required.");

        await outbox.PublishAsync(db, new GroupAuditRecorded(audit.ActorId, audit.ResourceId, audit.OccurredAt, group.Action, group.Added, group.Removed), token);
    }
}
