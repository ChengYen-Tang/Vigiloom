using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Application.Timeline;

namespace Vigiloom.Operations.ApplicationLogs;

/// <summary>Stores all retained logs and timeline entries for one export atomically.</summary>
public sealed class ApplicationLogIngestion(IDbContextFactory<CentralLogsDbContext> contexts, TimelineWriter timeline, ChangeSignals? changes = null)
{
    public Task<LogReceipt> ReceiveAsync(ApplicationLogSubmission submission, CancellationToken token) => ReceiveBatchAsync([submission], token);

    public Task<LogReceipt> ReceiveGroupedAsync(ApplicationLogBatch batch, CancellationToken token) =>
        ReceiveSourcesAsync([batch], token);

    public Task<LogReceipt> ReceiveSourcesAsync(ApplicationLogBatch[] batches, CancellationToken token)
    {
        if (batches is not { Length: > 0 and <= 256 }) return Task.FromResult(new LogReceipt(LogReceiptStatus.Invalid));
        HashSet<Guid> sources = new(batches.Length);
        List<ApplicationLogSubmission> submissions = [];
        foreach (ApplicationLogBatch batch in batches)
        {
            if (batch is null || batch.SourceId.Version != 7 || !sources.Add(batch.SourceId) ||
                batch.Resources is not { Count: > 0 and <= 256 })
                return Task.FromResult(new LogReceipt(LogReceiptStatus.Invalid));
            foreach (ApplicationLogResource resource in batch.Resources)
            {
                if (resource?.Scopes is not { Count: > 0 } || submissions.Count + resource.Scopes.Count > 256)
                    return Task.FromResult(new LogReceipt(LogReceiptStatus.Invalid));
                foreach (ApplicationLogScope scope in resource.Scopes)
                {
                    if (scope is null) return Task.FromResult(new LogReceipt(LogReceiptStatus.Invalid));
                    submissions.Add(new(batch.SourceId, scope.ServiceId, scope.InstanceId, resource.ResourcePayload,
                        scope.ScopePayload, resource.ResourceSchemaUrl, scope.ScopeSchemaUrl, scope.Items));
                }
            }
        }
        return StoreAsync(submissions, token);
    }

    public Task<LogReceipt> ReceiveBatchAsync(IReadOnlyList<ApplicationLogSubmission> submissions, CancellationToken token)
    {
        if (submissions is not { Count: > 0 and <= 256 } || submissions[0] is null ||
            submissions.Any(s => s?.SourceId != submissions[0].SourceId))
            return Task.FromResult(new LogReceipt(LogReceiptStatus.Invalid));
        return StoreAsync(submissions, token);
    }

    private async Task<LogReceipt> StoreAsync(IReadOnlyList<ApplicationLogSubmission> submissions, CancellationToken token)
    {
        int count = 0;
        long bytes = 0;
        HashSet<byte[]> resources = new(ReferenceEqualityComparer.Instance);
        foreach (ApplicationLogSubmission? submission in submissions)
        {
            if (submission is null || submission.SourceId.Version != 7 || submission.ServiceId.Version != 7 ||
                submission.InstanceId is { Version: not 7 } || submission.ResourcePayload is null or { Length: > 65536 } ||
                submission.ScopePayload is null or { Length: > 65536 } || submission.ResourceSchemaUrl is null or { Length: > 2048 } ||
                submission.ScopeSchemaUrl is null or { Length: > 2048 } || submission.Items is not { Count: > 0 and <= 10000 })
                return new(LogReceiptStatus.Invalid);
            if (resources.Add(submission.ResourcePayload)) bytes += submission.ResourcePayload.Length;
            bytes += submission.ScopePayload.Length;
            count += submission.Items.Count;
            if (count > 10000) return new(LogReceiptStatus.BatchTooLarge);
            foreach (ApplicationLogItem? item in submission.Items)
            {
                if (item is null || item.OccurredAt == default || item.OccurredAt.Offset != TimeSpan.Zero ||
                    item.RecordPayload is null or { Length: > 262144 } || !ValidId(item.TraceId, 16) || !ValidId(item.SpanId, 8))
                    return new(LogReceiptStatus.Invalid);
                bytes += item.RecordPayload.Length;
                if (bytes > 4 * 1024 * 1024 + 65536) return new(LogReceiptStatus.BatchTooLarge);
            }
        }
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Guid[] serviceIds = submissions.Select(x => x.ServiceId).Distinct().ToArray();
        HashSet<Guid> removedServices = (await ApplicationHistoryDeletion.FindDeletedAsync(db, serviceIds, token)).ToHashSet();
        Guid[] instanceIds = submissions.Where(s => s.InstanceId.HasValue).Select(s => s.InstanceId!.Value).Distinct().ToArray();
        HashSet<Guid> deleted = (await InstanceHistoryDeletion.FindDeletedAsync(db, instanceIds, token)).ToHashSet();
        DateTimeOffset received = DateTimeOffset.UtcNow;
        List<LogRecord> logs = new(count);
        foreach (ApplicationLogSubmission submission in submissions)
        {
            if (removedServices.Contains(submission.ServiceId) || submission.InstanceId is Guid instanceId && deleted.Contains(instanceId)) continue;
            LogContext context = new()
            {
                ServiceId = submission.ServiceId, ResourcePayload = submission.ResourcePayload, ScopePayload = submission.ScopePayload,
                ResourceSchemaUrl = submission.ResourceSchemaUrl, ScopeSchemaUrl = submission.ScopeSchemaUrl
            };
            foreach (ApplicationLogItem? item in submission.Items)
            {
                LogRecord log = new()
                {
                    ServiceId = submission.ServiceId, InstanceId = submission.InstanceId, Context = context,
                    OccurredAt = item.OccurredAt, ReceivedAt = received, UsedReceivedTime = item.UsedReceivedTime,
                    UsedObservedTime = item.UsedObservedTime, TraceId = item.TraceId, SpanId = item.SpanId, RecordPayload = item.RecordPayload
                };
                logs.Add(log);
                db.LogRecords.Add(log);
            }
        }
        if (logs.Count == 0) return new(LogReceiptStatus.Accepted);
        await db.SaveChangesAsync(token);
        IEnumerable<(EventTimelineEntry, long RowId)> entries = logs.Select(item => (new EventTimelineEntry("service-log", item.OccurredAt, item.ServiceId, "service",
            "應用程式日誌", item.TraceId is { Length: > 0 } ? $"Trace {Convert.ToHexStringLower(item.TraceId)}" :
                $"服務實例 {item.InstanceId?.ToString("D") ?? "未指定"}", $"/services/{item.ServiceId:D}"), item.RowId));
        await timeline.AppendLocalAsync(entries, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
        await transaction.CommitAsync(token);
        changes?.Mark(ChangeArea.Application | ChangeArea.Events);
        return new(LogReceiptStatus.Accepted);
    }

    private static bool ValidId(byte[]? value, int length) => value is null || value.Length == length && value.AsSpan().IndexOfAnyExcept((byte)0) >= 0;
}
