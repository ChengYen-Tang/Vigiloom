using System.Text.Json;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security;

internal sealed class DetectionTimelineWriter(EventOutbox writer) : IDetectionTimelineWriter
{
    public async Task WriteAsync(SecurityAnalysisDbContext db, IReadOnlyList<EventTimelineEntry> entries, CancellationToken token)
    {
        // Inventory keys can be 2048 characters; one event fits the nested JSON outbox limit.
        foreach (var batch in entries.Chunk(1))
        {
            var deliveries = batch.Select(entry => new EventTimelineDelivery(Guid.CreateVersion7(), entry)).ToArray();
            var work = new ServiceWork(EventTimelineWork.BatchKind, JsonSerializer.Serialize(new EventTimelineBatch(deliveries)));
            await writer.WriteAsync(new ServiceEvent(Guid.CreateVersion7(), work.Kind, work.Payload), db, token);
        }
    }
}
