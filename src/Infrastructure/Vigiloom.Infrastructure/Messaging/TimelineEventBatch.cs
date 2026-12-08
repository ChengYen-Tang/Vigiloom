using System.Text.Json;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Scheduling.Outbox;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Batches independent timeline entries within the encoded Outbox envelope limit.</summary>
public static class TimelineEventBatch
{
    private const int MaximumEntries = 32;
    // Allows for the event envelope, array delimiters and separators.
    private const int MaximumEntryBytes = OutboxWriter.DefaultMaximumPayloadLength - 512;

    public static IEnumerable<ServiceEvent> Create(IEnumerable<EventTimelineDelivery> entries)
    {
        List<EventTimelineDelivery> items = new(MaximumEntries);
        int size = 0;
        foreach (EventTimelineDelivery item in entries)
        {
            int encoded = JsonEncodedText.Encode(JsonSerializer.Serialize(item)).EncodedUtf8Bytes.Length;
            if (items.Count > 0 && (items.Count == MaximumEntries || size + encoded > MaximumEntryBytes))
            {
                yield return Wrap(items);
                items.Clear();
                size = 0;
            }
            items.Add(item);
            size += encoded;
        }
        if (items.Count > 0) yield return Wrap(items);
    }

    private static ServiceEvent Wrap(List<EventTimelineDelivery> items) =>
        new(Guid.CreateVersion7(), EventTimelineWork.BatchKind, JsonSerializer.Serialize(new EventTimelineBatch([.. items])));
}
