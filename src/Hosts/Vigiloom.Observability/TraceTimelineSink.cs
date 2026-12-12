using System.Data.Common;
using Microsoft.Data.SqlClient;
using OpenTelemetry.Proto.Trace.V1;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability;

internal sealed class TraceTimelineSink(OutboxWriter outbox) : ITraceTimelineSink
{
    public async Task RecordAsync(Guid serviceId, Guid? instanceId, IEnumerable<Span> spans, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        IEnumerable<Span> important = spans.Where(TraceEvidence.ShouldRetain).GroupBy(span => span.TraceId)
            .Select(group => group.FirstOrDefault(TraceEvidence.Failed) ?? group.First());
        IEnumerable<EventTimelineDelivery> items = important.Select(span => new EventTimelineDelivery(Guid.CreateVersion7(),
            new EventTimelineEntry("service-trace", DateTimeOffset.UnixEpoch.AddTicks((long)(span.StartTimeUnixNano / 100)),
                serviceId, "service", TraceEvidence.Failed(span) ? TraceTimelineSummary.Failed : TraceTimelineSummary.Slow,
                $"Trace {Convert.ToHexStringLower(span.TraceId.Span)}", $"/services/{serviceId:D}"))
            { TraceId = span.TraceId.ToByteArray(), InstanceId = instanceId });
        foreach (ServiceEvent batch in TimelineEventBatch.Create(items))
            await outbox.WriteAsync(EventOutbox.Wrap(batch.Id, batch.Kind, batch.Payload), (SqlConnection)connection, (SqlTransaction)transaction, token);
    }
}
