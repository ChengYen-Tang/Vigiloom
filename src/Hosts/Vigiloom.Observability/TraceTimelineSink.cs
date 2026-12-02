using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using OpenTelemetry.Proto.Trace.V1;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability;

internal sealed class TraceTimelineSink(OutboxWriter outbox) : ITraceTimelineSink
{
    public async Task RecordAsync(Guid serviceId, Guid? instanceId, IEnumerable<Span> spans, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        var failures = spans.Where(span => span.Status?.Code == Status.Types.StatusCode.Error)
            .DistinctBy(span => span.TraceId);
        foreach (var batch in failures.Chunk(32))
        {
            var items = batch.Select(span => new EventTimelineDelivery(Guid.CreateVersion7(),
                new EventTimelineEntry("service-trace", DateTimeOffset.UnixEpoch.AddTicks((long)(span.StartTimeUnixNano / 100)),
                    serviceId, "service", "應用程式追蹤失敗", $"Trace {Convert.ToHexStringLower(span.TraceId.Span)}", $"/services/{serviceId:D}"))
                { TraceId = span.TraceId.ToByteArray(), InstanceId = instanceId }).ToArray();
            var id = Guid.CreateVersion7();
            var work = new ServiceWork(EventTimelineWork.BatchKind, JsonSerializer.Serialize(new EventTimelineBatch(items)));
            await outbox.WriteAsync(EventOutbox.Wrap(id, work.Kind, work.Payload), (SqlConnection)connection, (SqlTransaction)transaction, token);
        }
    }
}
