using System.Text.Json.Serialization;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Network;

namespace Vigiloom.Contracts.Exports;

[JsonConverter(typeof(JsonStringEnumConverter<ExportKind>))]
public enum ExportKind { HostLogs = 1, HostMetrics, Ping, ServiceLogs, Traces, Incidents }

public sealed record ExportSelection(ExportKind Kind, Guid ResourceId, DateTimeOffset From, DateTimeOffset Until,
    HostLogFilter? LogFilter = null, AgentMetricKind? Metric = null, string? Location = null,
    string? Target = null, string? AdapterId = null, Guid? InstanceId = null, string? TraceId = null)
{
    public bool IsValid()
    {
        if (ResourceId.Version != 7 || From.Offset != TimeSpan.Zero || Until.Offset != TimeSpan.Zero ||
            Until <= From || Until - From > TimeSpan.FromDays(31)) return false;
        if (Kind != ExportKind.HostLogs && LogFilter is not null || Kind != ExportKind.HostMetrics && Metric.HasValue ||
            Kind != ExportKind.Ping && (Location is not null || Target is not null || AdapterId is not null) ||
            Kind is not (ExportKind.ServiceLogs or ExportKind.Traces) && (InstanceId.HasValue || TraceId is not null)) return false;
        return Kind switch
        {
            ExportKind.HostLogs => LogFilter is null || LogFilter.Page == 1 && LogFilter.IsValid(),
            ExportKind.HostMetrics => Until - From <= TimeSpan.FromHours(24) && (!Metric.HasValue || Enum.IsDefined(Metric.Value)),
            ExportKind.Ping => PingHistoryValidation.Valid(PingQuery(1)),
            ExportKind.ServiceLogs or ExportKind.Traces => InstanceId is not { Version: not 7 } &&
                (TraceId is null || TraceId.Length == 32 && TraceId.All(char.IsAsciiHexDigit)),
            ExportKind.Incidents => true,
            _ => false
        };
    }

    public PingHistoryQuery PingQuery(int page) => new(ResourceId, From, Until, Target, Location ?? "", page, AdapterId: AdapterId);
}

public sealed record MonitoringExport(ExportSelection[] Files, EventTimelineQuery? EventPage = null)
{
    public bool IsValid() => EventPage is null
        ? Files is { Length: > 0 } && Files.All(file => file is not null && file.IsValid())
        : Files is { Length: 0 } && EventPage.Page is >= 1 and <= 20 && EventPage.Until > EventPage.From &&
          EventPage.Until - EventPage.From <= TimeSpan.FromDays(31) && EventPage.GroupId is not { Version: not 7 };
}

public sealed record ExportGrant(Guid CredentialId, MonitoringExport Selection);
public sealed record ExportTicket(string Ticket);
public sealed record ExportDownload(string Path, string Method, ExportTicket Body, DateTimeOffset ExpiresAt, string ContentType);
