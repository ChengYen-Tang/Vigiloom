using System.Text.Json;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
public sealed class TimelineEventBatchTests
{
    [TestMethod]
    public void PreservesEntriesAndLimitsCountAndSerializedEnvelope()
    {
        Guid resourceId = Guid.CreateVersion7();
        EventTimelineEntry entry = new("inventory", DateTimeOffset.UtcNow, resourceId, "device", "Changed", "Reference", "/devices");
        EventTimelineDelivery[] small = Enumerable.Range(0, 33).Select(_ => new EventTimelineDelivery(Guid.CreateVersion7(), entry)).ToArray();
        ServiceEvent[] countLimited = TimelineEventBatch.Create(small).ToArray();
        Assert.HasCount(2, countLimited);
        Assert.AreSequenceEqual(small, Unpack(countLimited));

        EventTimelineDelivery[] escaped = Enumerable.Range(0, 16).Select(_ => new EventTimelineDelivery(Guid.CreateVersion7(),
            entry with { Evidence = new string('界', 300) })).ToArray();
        ServiceEvent[] sizeLimited = TimelineEventBatch.Create(escaped).ToArray();
        Assert.IsGreaterThan(1, sizeLimited.Length);
        Assert.AreSequenceEqual(escaped, Unpack(sizeLimited));
        foreach (ServiceEvent batch in sizeLimited)
            Assert.IsLessThanOrEqualTo(OutboxWriter.DefaultMaximumPayloadLength, EventOutbox.Wrap(batch.Id, batch.Kind, batch.Payload).Payload.Length);
    }

    private static EventTimelineDelivery[] Unpack(IEnumerable<ServiceEvent> events) => events
        .SelectMany(batch => JsonSerializer.Deserialize<EventTimelineBatch>(batch.Payload)!.Items).ToArray();
}
