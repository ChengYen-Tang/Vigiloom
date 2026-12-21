using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Infrastructure.Clients.Activity;

public sealed class EventTimelineAudit(RemoteTimelineReader remote, TimeProvider clock)
{
    public async Task RecordEvidenceAsync(Guid actor, EventEvidenceAccessed evidence, CancellationToken token)
    {
        OperationAudit entry = new(actor, evidence.DeviceId ?? evidence.EvidenceId, clock.GetUtcNow().ToUniversalTime(), evidence);
        await remote.RecordAsync(entry, token);
    }

    public async Task RecordAsync(Guid actor, EventTimelineQuery query, int count, bool exported, CancellationToken token)
    {
        OperationAudit entry = new(actor, actor, clock.GetUtcNow().ToUniversalTime(), new EventTimelineAccessed(query.From.ToUniversalTime(), query.Until.ToUniversalTime(),
            query.GroupId, query.Source, query.Page, count, exported));
        await remote.RecordAsync(entry, token);
    }
}
