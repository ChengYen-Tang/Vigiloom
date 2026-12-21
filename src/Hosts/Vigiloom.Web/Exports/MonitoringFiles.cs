using System.IO.Compression;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Exports;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Activity;
using Vigiloom.Infrastructure.Clients.Applications;
using Vigiloom.Infrastructure.Clients.HostMonitoring;
using Vigiloom.Infrastructure.Clients.Network;

namespace Vigiloom.Web.Exports;

internal sealed class MonitoringFiles(RemoteHostLogs logs, IHostMetricHistory metrics, IDeviceManagement devices,
    RemotePingHistory ping, ServiceQueries services, EventTimelineAudit audit, EventTimelineReader timeline)
{
    public async Task WriteAsync(Stream output, MonitoringExport request, Guid actor, CancellationToken token)
    {
        if (request.EventPage is EventTimelineQuery query)
        {
            EventTimelinePage page = await timeline.GetAsync(query, token);
            await audit.RecordAsync(actor, query, page.Items.Count, true, token);
            await using CsvWriter csv = new(output);
            await csv.RowAsync(token, "TimeUtc", "Source", "ResourceId", "ResourceKind", "Summary", "Evidence", "Link", "RuleLink");
            foreach (EventTimelineEntry row in page.Items)
                await csv.RowAsync(token, row.Time, row.Source, row.ResourceId, row.ResourceKind, row.Summary, row.Evidence, row.Link, row.RuleLink);
            return;
        }
        if (request.Files.Length == 1)
        {
            await WriteFileAsync(output, request.Files[0], actor, token);
            return;
        }

        await using ZipArchive archive = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null, token);
        int index = 0;
        foreach (ExportSelection file in request.Files)
        {
            ZipArchiveEntry entry = archive.CreateEntry($"{++index}-{file.Kind}-{file.ResourceId:D}.csv", CompressionLevel.Fastest);
            await using Stream stream = await entry.OpenAsync(token);
            await WriteFileAsync(stream, file, actor, token);
        }
    }

    private async Task WriteFileAsync(Stream output, ExportSelection file, Guid actor, CancellationToken token)
    {
        (string kind, Guid? device) = file.Kind switch
        {
            ExportKind.HostLogs => ("export-host-logs", file.ResourceId),
            ExportKind.HostMetrics => ("export-host-metrics", file.ResourceId),
            ExportKind.Ping => ("export-ping", file.ResourceId),
            ExportKind.ServiceLogs => ("export-service-logs", (Guid?)null),
            ExportKind.Traces => ("export-traces", null),
            ExportKind.Incidents => ("export-incidents", null),
            _ => throw new ArgumentException("Unknown export type.")
        };
        await audit.RecordEvidenceAsync(actor, new(kind, file.ResourceId, device) { From = file.From, Until = file.Until }, token);
        await using CsvWriter csv = new(output);
        switch (file.Kind)
        {
            case ExportKind.HostLogs:
                await HostLogsAsync(csv, file, token);
                break;
            case ExportKind.HostMetrics:
                await HostMetricsAsync(csv, file, token);
                break;
            case ExportKind.Ping:
                await PingAsync(csv, file, token);
                break;
            case ExportKind.ServiceLogs:
                await csv.RowAsync(token, "OccurredAtUtc", "ReceivedAtUtc", "InstanceId", "Severity", "Body", "BodyTruncated", "TraceId", "SpanId");
                await EvidenceAsync(page => services.LogsAsync(file.ResourceId, file.From, file.Until, page, file.TraceId, token, file.InstanceId),
                    row => csv.RowAsync(token, row.OccurredAt, row.ReceivedAt, row.InstanceId, row.Severity, row.Body, row.BodyTruncated, row.TraceId, row.SpanId));
                break;
            case ExportKind.Traces:
                await csv.RowAsync(token, "StartedAtUtc", "EndedAtUtc", "ReceivedAtUtc", "InstanceId", "Name", "Status", "TraceId", "SpanId", "ParentSpanId");
                await EvidenceAsync(page => services.TracesAsync(file.ResourceId, file.From, file.Until, page, token, file.InstanceId, file.TraceId),
                    row => csv.RowAsync(token, row.StartedAt, row.EndedAt, row.ReceivedAt, row.InstanceId, row.Name, row.Status, row.TraceId, row.SpanId, row.ParentSpanId));
                break;
            case ExportKind.Incidents:
                await csv.RowAsync(token, "MinuteUtc", "InstanceId", "Kind", "Description", "TraceId");
                await EvidenceAsync(page => services.IncidentEvidenceAsync(file.ResourceId, file.From, file.Until, page, token),
                    row => csv.RowAsync(token, row.Minute, row.InstanceId, row.Kind, row.Description, row.TraceId));
                break;
            default:
                throw new ArgumentException("Unknown export type.");
        }
    }

    private async Task HostLogsAsync(CsvWriter csv, ExportSelection file, CancellationToken token)
    {
        await csv.RowAsync(token, "OccurredAtUtc", "ReceivedAtUtc", "AgentId", "MessageId", "SourceId", "SourceKind", "SourceName",
            "Channel", "Provider", "EventId", "Level", "User", "Process", "Content");
        string? cursor = null;
        do
        {
            HostLogPage result = await logs.ReadAsync(file.ResourceId, file.From, file.Until, cursor, file.LogFilter?.FileId,
                token, file.LogFilter, summaryOnly: false) ?? throw new InvalidOperationException("Host not found.");
            foreach (HostLogEntry row in result.Items)
                await csv.RowAsync(token, row.OccurredAt, row.ReceivedAt, row.AgentId, row.MessageId, row.SourceId, row.SourceKind,
                    row.SourceName, row.Channel, row.Provider, row.EventId, row.Level, row.EventUser ?? row.User, row.EventProcess ?? row.Process, row.Content);
            cursor = result.NextCursor;
        } while (cursor is not null);
    }

    private async Task HostMetricsAsync(CsvWriter csv, ExportSelection file, CancellationToken token)
    {
        await csv.RowAsync(token, "OccurredAtUtc", "ReceivedAtUtc", "AgentId", "Metric", "Source", "Dimension", "Value");
        string? cursor = null;
        do
        {
            HostMetricPage result = await metrics.GetAsync(file.ResourceId, file.From, file.Until, cursor, file.Metric, token)
                ?? throw new InvalidOperationException("Metrics unavailable.");
            foreach (HostMetricValue row in result.Items)
                await csv.RowAsync(token, row.OccurredAt, row.ReceivedAt, row.AgentId, row.Kind, row.Source, row.Dimension, row.Value);
            cursor = result.NextCursor;
        } while (cursor is not null);
    }

    private async Task PingAsync(CsvWriter csv, ExportSelection file, CancellationToken token)
    {
        if (await devices.GetAsync(file.ResourceId, token) is null) throw new InvalidOperationException("Device not found.");
        await csv.RowAsync(token, "RowType", "OccurredAtUtc", "ReceivedAtUtc", "Target", "Location", "Outcome", "Succeeded",
            "LatencyMilliseconds", "ResolvedAddress", "Attempts", "Successes", "Timeouts", "Unreachable", "DnsErrors",
            "PermissionDenied", "MonitorErrors", "UnknownFailures", "AverageMilliseconds", "MinimumMilliseconds", "MaximumMilliseconds",
            "LatencyOverflow", "LastOccurredAtUtc", "RollupsPending", "AdapterId");
        long count = 0;
        for (int page = 1; ; page++)
        {
            PingHistoryPage result = await ping.QueryAsync(file.PingQuery(page), false, token)
                ?? throw new InvalidOperationException("Ping history unavailable.");
            // Buckets cover the whole range and are repeated on each raw page.
            if (page == 1)
                foreach (PingHistoryBucket bucket in result.Buckets)
                    await csv.RowAsync(token, "Bucket", bucket.Start, null, file.Target, file.Location, null, null, null, null,
                        bucket.Attempts, bucket.Successes, bucket.Timeouts, bucket.Unreachable, bucket.DnsErrors, bucket.PermissionDenied,
                        bucket.MonitorErrors, bucket.UnknownFailures, bucket.AverageMilliseconds, bucket.MinimumMilliseconds,
                        bucket.MaximumMilliseconds, bucket.LatencyOverflow, bucket.LastOccurredAt, result.RollupsPending, file.AdapterId);
            foreach (PingHistorySample row in result.Items)
                await csv.RowAsync(token, "Sample", row.OccurredAt, row.ReceivedAt, row.Target ?? file.Target, file.Location,
                    row.Outcome, row.Succeeded, row.LatencyMilliseconds, row.ResolvedAddress, null, null, null, null, null, null,
                    null, null, null, null, null, null, null, result.RollupsPending, file.AdapterId);
            count += result.Items.Count;
            if (count >= result.Total) return;
            if (result.Items.Count == 0 || page == 10000) throw new InvalidOperationException("Incomplete Ping history.");
        }
    }

    private static async Task EvidenceAsync<T>(Func<int, Task<ServiceEvidencePage<T>>> read, Func<T, Task> write)
    {
        for (int page = 1; ; page++)
        {
            ServiceEvidencePage<T> result = await read(page);
            if (result.Truncated || result.Incomplete) throw new InvalidOperationException("Incomplete evidence. Narrow the time range.");
            foreach (T item in result.Items) await write(item);
            if (!result.HasMore) return;
        }
    }
}
