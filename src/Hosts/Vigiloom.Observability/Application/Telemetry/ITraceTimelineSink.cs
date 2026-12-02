using System.Data.Common;
using OpenTelemetry.Proto.Trace.V1;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Stages accepted trace summaries in the source transaction.</summary>
public interface ITraceTimelineSink
{
    Task RecordAsync(Guid serviceId, Guid? instanceId, IEnumerable<Span> spans, DbConnection connection, DbTransaction transaction, CancellationToken token);
}
