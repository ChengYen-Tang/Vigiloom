using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security;

internal sealed class DetectionTimelineWriter(EventOutbox writer) : IDetectionTimelineWriter
{
    public async Task WriteAsync(SecurityAnalysisDbContext db, IReadOnlyList<EventTimelineEntry> entries, CancellationToken token)
    {
        foreach (ServiceEvent batch in TimelineEventBatch.Create(entries.Select(entry => new EventTimelineDelivery(Guid.CreateVersion7(), entry))))
            await writer.WriteAsync(batch, db, token);
    }
}
