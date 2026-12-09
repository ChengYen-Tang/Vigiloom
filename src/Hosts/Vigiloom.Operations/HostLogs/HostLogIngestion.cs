using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.Application;
using Admission = Vigiloom.Operations.LogAdmission.LogAdmission;
using Vigiloom.Operations.LogAdmission;

namespace Vigiloom.Operations.HostLogs;

/// <summary>Stores authenticated host Logs, shared quota usage and security work atomically.</summary>
public sealed class HostLogIngestion(IDbContextFactory<CentralLogsDbContext> contexts, EventOutbox events, TimelineWriter timeline)
{
    public async Task<LogReceipt> ReceiveAsync(HostLogSubmission submission, CancellationToken token)
    {
        if (submission.AgentId.Version != 7 || submission.DeviceId.Version != 7 || submission.DeviceGeneration < 0 || submission.Batch is null)
            return new(LogReceiptStatus.Invalid);
        try { _ = AgentLogBatchCodec.Serialize(submission.Batch); }
        catch (ArgumentException) { return new(LogReceiptStatus.Invalid); }
        AgentLogBatch? batch = submission.Batch;
        await using CentralLogsDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        if (await DeviceHistoryDeletion.IsDeletedAsync(db, submission.DeviceId, token)) return new(LogReceiptStatus.Invalid);
        await using (System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand())
        {
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @result;";
            System.Data.Common.DbParameter? parameter = command.CreateParameter();
            parameter.ParameterName = "@resource";
            parameter.Value = $"Vigiloom.HostLogs.{submission.AgentId:D}";
            command.Parameters.Add(parameter);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(token)) < 0) return new(LogReceiptStatus.Busy);
        }
        Guid[] ids = batch.Items.Select(item => item.MessageId).ToArray();
        Dictionary<Guid, HostLog> existing = await db.HostLogs.AsNoTracking().Where(log => log.AgentId == submission.AgentId && ids.Contains(log.MessageId))
            .ToDictionaryAsync(log => log.MessageId, token);
        foreach (AgentLogRecord? item in batch.Items)
            if (existing.TryGetValue(item.MessageId, out HostLog? previous) && !previous.Matches(batch, item))
                return new(LogReceiptStatus.Conflict);
        List<Guid> newIds = new(batch.Items.Count - existing.Count);
        List<(EventTimelineEntry Entry, HostLog Log)> entries = new(batch.Items.Count - existing.Count);
        DateTimeOffset receivedAt = DateTimeOffset.UtcNow;
        for (int i = 0; i < batch.Items.Count; i++)
        {
            if (existing.ContainsKey(batch.Items[i].MessageId)) continue;
            newIds.Add(batch.Items[i].MessageId);
            HostLog log = new(submission.AgentId, batch, i, receivedAt);
            db.HostLogs.Add(log);
            AgentLogRecord item = batch.Items[i];
            entries.Add((new("host-log", receivedAt, submission.DeviceId, "device",
                item.Gap is null ? $"主機日誌：{batch.SourceName}" : $"主機日誌採集缺口：{batch.SourceName}",
                $"解析版本 {batch.ParserVersion}；{submission.AgentId:D}/{item.MessageId:D}；原文：{(item.Content.Length > 512 ? item.Content[..512] + "…" : item.Content)}",
                $"/devices/{submission.DeviceId:D}/host-logs/{submission.AgentId:D}/{item.MessageId:D}"), log));
        }
        if (newIds.Count == 0) return new(LogReceiptStatus.Accepted);
        await db.SaveChangesAsync(token);
        await timeline.AppendLocalAsync(entries.Select(item => (item.Entry, item.Log.RowId)), db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
        HostLogDispatch dispatch = new(submission.AgentId, submission.DeviceId, submission.DeviceGeneration, newIds);
        Guid deliveryId = Guid.CreateVersion7();
        await events.WriteAsync(new ServiceEvent(deliveryId, HostLogDispatch.CombinedMessageType, JsonSerializer.Serialize(dispatch)), db, token);
        db.HostLogSecurityReferences.AddRange(newIds.Select(id => new HostLogSecurityReference
            { DeliveryId = deliveryId, AgentId = submission.AgentId, MessageId = id }));
        await db.SaveChangesAsync(token);

        // Quota rejection rolls back the Logs, timeline, and staged security event together.
        LogAdmissionResult admission = await Admission.AdmitAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new(LogSourceKind.Agent, submission.AgentId), newIds.Count, token);
        if (admission.Status != LogAdmissionStatus.Accepted)
            return new(admission.Status switch
            {
                LogAdmissionStatus.RateLimited => LogReceiptStatus.RateLimited,
                LogAdmissionStatus.BatchTooLarge => LogReceiptStatus.BatchTooLarge,
                _ => LogReceiptStatus.Busy
            }, admission.RetryAfter);
        await transaction.CommitAsync(token);
        return new(LogReceiptStatus.Accepted);
    }
}
