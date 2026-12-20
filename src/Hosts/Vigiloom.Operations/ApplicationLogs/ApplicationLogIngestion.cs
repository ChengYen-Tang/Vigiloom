using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Application.Timeline;
using Admission = Vigiloom.Operations.LogAdmission.LogAdmission;
using Vigiloom.Operations.LogAdmission;

namespace Vigiloom.Operations.ApplicationLogs;

/// <summary>Stores an authorized application Log scope and charges the shared quota atomically.</summary>
public sealed class ApplicationLogIngestion(IDbContextFactory<CentralLogsDbContext> contexts, TimelineWriter timeline, ChangeSignals? changes = null)
{
    public async Task<LogReceipt> ReserveAsync(ApplicationLogReservation input, CancellationToken token)
    {
        if (input.SourceId.Version != 7 || input.Count is < 1 or > 10_000) return new(LogReceiptStatus.Invalid);
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Log reservation requires an independent transaction.");
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        LogAdmissionResult admission = await Admission.ReserveAsync(db.Database.GetDbConnection(), input.SourceId, input.Count, token);
        return Receipt(admission);
    }

    public Task<LogReceipt> ReceiveAsync(ApplicationLogSubmission submission, CancellationToken token) => ReceiveBatchAsync([submission], token);

    public Task<LogReceipt> ReceiveGroupedAsync(ApplicationLogBatch batch, CancellationToken token)
    {
        if (batch?.Resources is not { Count: > 0 and <= 256 } ||
            batch.Resources.Any(resource => resource?.Scopes is null || resource.Scopes.Any(scope => scope is null)) ||
            batch.Resources.Sum(resource => (long)resource.Scopes.Count) > 256)
            return Task.FromResult(new LogReceipt(LogReceiptStatus.Invalid));
        ApplicationLogSubmission[] submissions = batch.Resources.SelectMany(resource => resource.Scopes.Select(scope =>
            new ApplicationLogSubmission(batch.SourceId, scope.ServiceId, scope.InstanceId, resource.ResourcePayload,
                scope.ScopePayload, resource.ResourceSchemaUrl, scope.ScopeSchemaUrl, scope.Items))).ToArray();
        return ReceiveBatchAsync(submissions, token, batch.AdditionalRecordCount);
    }

    public async Task<LogReceipt> ReceiveBatchAsync(IReadOnlyList<ApplicationLogSubmission> submissions, CancellationToken token,
        int additionalRecordCount = 0)
    {
        if (submissions is not { Count: > 0 and <= 256 } || submissions[0] is null ||
            additionalRecordCount is < 0 or >= 10000) return new(LogReceiptStatus.Invalid);
        Guid sourceId = submissions[0].SourceId;
        int count = 0;
        long bytes = 0;
        HashSet<byte[]> resources = new(ReferenceEqualityComparer.Instance);
        foreach (ApplicationLogSubmission? submission in submissions)
        {
            if (submission is null || submission.SourceId != sourceId || submission.SourceId.Version != 7 || submission.ServiceId.Version != 7 ||
                submission.InstanceId is { Version: not 7 } || submission.ResourcePayload is null or { Length: > 65536 } ||
                submission.ScopePayload is null or { Length: > 65536 } || submission.ResourceSchemaUrl is null or { Length: > 2048 } ||
                submission.ScopeSchemaUrl is null or { Length: > 2048 } || submission.Items is not { Count: > 0 and <= 10000 })
                return new(LogReceiptStatus.Invalid);
            if (resources.Add(submission.ResourcePayload)) bytes += submission.ResourcePayload.Length;
            bytes += submission.ScopePayload.Length;
            count += submission.Items.Count;
            if (count + additionalRecordCount > 10000) return new(LogReceiptStatus.BatchTooLarge);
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
        Guid[] instanceIds = submissions.Where(s => s.InstanceId.HasValue).Select(s => s.InstanceId!.Value).Distinct().ToArray();
        HashSet<Guid> deleted = (await InstanceHistoryDeletion.FindDeletedAsync(db, instanceIds, token)).ToHashSet();
        DateTimeOffset received = DateTimeOffset.UtcNow;
        List<LogRecord> logs = new(count);
        foreach (ApplicationLogSubmission? submission in submissions)
        {
            if (submission.InstanceId is Guid instanceId && deleted.Contains(instanceId)) continue;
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
        if (logs.Count == 0 && additionalRecordCount == 0) return new(LogReceiptStatus.Accepted);
        await db.SaveChangesAsync(token);
        IEnumerable<(EventTimelineEntry, long RowId)> entries = logs.Select(item => (new EventTimelineEntry("service-log", item.OccurredAt, item.ServiceId, "service",
            "應用程式日誌", item.TraceId is { Length: > 0 } ? $"Trace {Convert.ToHexStringLower(item.TraceId)}" :
                $"服務實例 {item.InstanceId?.ToString("D") ?? "未指定"}", $"/services/{item.ServiceId:D}"), item.RowId));
        await timeline.AppendLocalAsync(entries, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
        // Take the shared quota lock only when the transaction is ready to commit.
        LogAdmissionResult admission = await Admission.AdmitAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new(LogSourceKind.Application, sourceId), logs.Count + additionalRecordCount, token);
        if (admission.Status != LogAdmissionStatus.Accepted)
            return Receipt(admission);
        await transaction.CommitAsync(token);
        changes?.Mark(ChangeArea.Application | ChangeArea.Events);
        return new(LogReceiptStatus.Accepted);
    }

    private static LogReceipt Receipt(LogAdmissionResult admission) => new(admission.Status switch
    {
        LogAdmissionStatus.Accepted => LogReceiptStatus.Accepted,
        LogAdmissionStatus.RateLimited => LogReceiptStatus.RateLimited,
        LogAdmissionStatus.BatchTooLarge => LogReceiptStatus.BatchTooLarge,
        _ => LogReceiptStatus.Busy
    }, admission.RetryAfter);

    private static bool ValidId(byte[]? value, int length) => value is null || value.Length == length && value.AsSpan().IndexOfAnyExcept((byte)0) >= 0;
}
