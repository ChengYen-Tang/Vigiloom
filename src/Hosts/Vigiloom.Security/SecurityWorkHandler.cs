using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Security.Application.Baseline;
using Vigiloom.Security.Application.Integrity;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Security.Application;

namespace Vigiloom.Security;

/// <summary>Consumes Host batches and commits security effects with the delivery receipt.</summary>
public sealed class SecurityWorkHandler(IConfiguration configuration, IHttpClientFactory clients, IEnumerable<IOutboxHandler>? handlers = null, IYaraTimelineWriter? timeline = null, Vigiloom.Infrastructure.Messaging.EventOutbox? workWriter = null, IDetectionTimelineWriter? detectionTimeline = null,
    IYaraScanNotifier? yaraNotifier = null, Vigiloom.Contracts.Notifications.INotificationWriter? notifications = null) : IServiceWorkHandler
{
    public async Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
    {
        string connectionString = configuration.GetConnectionString("Security") ?? throw new InvalidOperationException("ConnectionStrings:Security is required.");
        if (work.Kind == nameof(DeviceDeleted))
        {
            DeviceDeleted deletion = JsonSerializer.Deserialize<DeviceDeleted>(work.Payload)
                ?? throw new ArgumentException("Device deletion is empty.");
            TransactionalWorkHandler deletionHandler = new(connectionString, async (_, sql, transaction, token) =>
            {
                await DeviceHistoryDeletion.ExecuteAsync(deletion, sql, transaction, token);
                return null;
            });
            return await deletionHandler.ExecuteAsync(work, cancellationToken);
        }
        if (work.Kind == nameof(YaraScanStarted))
        {
            YaraScanStarted started = JsonSerializer.Deserialize<YaraScanStarted>(work.Payload) ?? throw new InvalidOperationException("Missing scan start.");
            if (started.ScanId.Version != 7 || started.AgentId.Version != 7 || started.DeviceId.Version != 7 ||
                started.StartedAt == default || started.StartedAt.Offset != TimeSpan.Zero)
                throw new ArgumentException("Invalid scan start.");
            TransactionalWorkHandler consumer = new(connectionString, async (_, sql, transaction, token) =>
            {
                if (await DeviceHistoryDeletion.IsDeletedAsync(sql, transaction, started.DeviceId, token)) return null;
                DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(sql,
                    sqlOptions => sqlOptions.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)).Options;
                await using SecurityAnalysisDbContext db = new(options);
                await db.Database.UseTransactionAsync(transaction, token);
                Domain.YaraScan? scan = await db.YaraScans.FromSql($"SELECT * FROM [security].[YaraScans] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {started.ScanId} AND [AgentId] = {started.AgentId} AND [DeviceId] = {started.DeviceId}").SingleOrDefaultAsync(token);
                if (scan is null) throw new InvalidOperationException("Scan start does not match a known scan.");
                if (scan.Outcome is null && scan.StartedAt is null)
                {
                    scan.StartedAt = started.StartedAt;
                    await db.SaveChangesAsync(token);
                }
                return null;
            });
            return await consumer.ExecuteAsync(work, cancellationToken);
        }
        if (work.Kind is HostLogDispatch.MessageType or HostLogDispatch.IocMessageType or HostLogDispatch.CombinedMessageType)
        {
            Dictionary<string, IOutboxHandler>? registered = (handlers ?? []).ToDictionary(handler => handler.MessageType, StringComparer.Ordinal);
            TransactionalWorkHandler consumer = new(connectionString, async (item, sql, transaction, token) =>
            {
                string[] kinds = item.Kind is HostLogDispatch.CombinedMessageType or HostLogDispatch.MessageType
                    ? [HostLogDispatch.MessageType, HostLogDispatch.IocMessageType] : [item.Kind];
                foreach (string? kind in kinds)
                {
                    if (!registered.TryGetValue(kind, out IOutboxHandler? handler)) throw new InvalidOperationException("Security log handler is missing.");
                    await handler.HandleAsync(new OutboxMessage(Guid.Parse(item.DeliveryId!), kind, item.Payload), sql, transaction, token);
                }
                return null;
            });
            string? logResult = await consumer.ExecuteAsync(work, cancellationToken);
            using HttpResponseMessage completed = await clients.CreateClient("operations").PostAsync($"internal/v1/host-logs/security-work/{work.DeliveryId}/complete", null, cancellationToken);
            completed.EnsureSuccessStatusCode();
            return logResult;
        }
        if (work.Kind == nameof(HostInventoryDelivery)) return await ApplyInventoryDeliveryAsync(work, connectionString, cancellationToken);
        if (work.Kind != nameof(HostSecurityBatchReady)) throw new InvalidOperationException("Unknown security work type.");
        HostSecurityBatchReady batch = JsonSerializer.Deserialize<HostSecurityBatchReady>(work.Payload) ?? throw new InvalidOperationException("Missing security batch.");
        string path = $"internal/v1/security-batches/{batch.AgentId:D}/{batch.BatchId:D}?deviceId={batch.DeviceId:D}";
        HttpClient host = clients.CreateClient("host");
        TransactionalWorkHandler handler = new(connectionString, async (_, sql, transaction, token) =>
        {
            if (await DeviceHistoryDeletion.IsDeletedAsync(sql, transaction, batch.DeviceId, token)) return null;
            using CancellationTokenSource fetch = CancellationTokenSource.CreateLinkedTokenSource(token);
            fetch.CancelAfter(host.Timeout);
            using HttpResponseMessage response = await host.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, fetch.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.Gone) return null;
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(AgentBatchCodec.MaximumBytes, fetch.Token);
            byte[] payload = await response.Content.ReadAsByteArrayAsync(fetch.Token);
            await ApplyAsync(batch, payload, sql, transaction, await NowAsync(sql, transaction, token), token);
            return null;
        });
        string? result = await handler.ExecuteAsync(work, cancellationToken);
        using HttpResponseMessage deleted = await host.DeleteAsync(path, cancellationToken);
        deleted.EnsureSuccessStatusCode();
        return result;
    }

    private async Task<string?> ApplyInventoryDeliveryAsync(ServiceWork work, string connectionString, CancellationToken cancellationToken)
    {
        HostInventoryDelivery delivery = JsonSerializer.Deserialize<HostInventoryDelivery>(work.Payload)
            ?? throw new InvalidOperationException("Missing inventory delivery.");
        if (!Guid.TryParse(work.DeliveryId, out Guid deliveryId) || deliveryId.Version != 7 ||
            delivery.AgentId.Version != 7 || delivery.DeviceId.Version != 7 || delivery.DeviceGeneration < 0)
            throw new InvalidOperationException("Invalid inventory delivery identity.");
        string path = FormattableString.Invariant($"internal/v1/security-inventory/{deliveryId:D}?agentId={delivery.AgentId:D}&deviceId={delivery.DeviceId:D}&deviceGeneration={delivery.DeviceGeneration}");
        HttpClient host = clients.CreateClient("host");
        TransactionalWorkHandler handler = new(connectionString, async (_, sql, transaction, token) =>
        {
            if (await DeviceHistoryDeletion.IsDeletedAsync(sql, transaction, delivery.DeviceId, token)) return null;
            using CancellationTokenSource fetch = CancellationTokenSource.CreateLinkedTokenSource(token);
            fetch.CancelAfter(host.Timeout);
            using HttpResponseMessage response = await host.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, fetch.Token);
            if (response.StatusCode == HttpStatusCode.Gone) return null;
            response.EnsureSuccessStatusCode();
            DateTimeOffset now = await NowAsync(sql, transaction, token);
            int count = 0;
            await foreach (HostInventoryPayload? chunk in response.Content.ReadFromJsonAsAsyncEnumerable<HostInventoryPayload>(cancellationToken: fetch.Token))
            {
                if (chunk is null || ++count > HostInventoryDelivery.MaximumChunks ||
                    chunk.Payload is not { Length: > 0 and <= AgentBatchCodec.MaximumBytes })
                    throw new InvalidOperationException("Invalid inventory chunk or delivery size.");
                HostSecurityBatchReady batch = new(delivery.AgentId, chunk.BatchId, delivery.DeviceId, delivery.DeviceGeneration, "inventory");
                await ApplyAsync(batch, chunk.Payload, sql, transaction, now, token);
            }
            if (count == 0) throw new InvalidOperationException("Missing inventory delivery.");
            return null;
        });
        string? result = await handler.ExecuteAsync(work, cancellationToken);
        using HttpResponseMessage completed = await host.DeleteAsync(path, cancellationToken);
        completed.EnsureSuccessStatusCode();
        return result;
    }

    private static async Task<DateTimeOffset> NowAsync(SqlConnection sql, SqlTransaction transaction, CancellationToken token)
    {
        await using SqlCommand time = new("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')", sql, transaction);
        return (DateTimeOffset)(await time.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Database clock unavailable."));
    }

    private async Task ApplyAsync(HostSecurityBatchReady batch, byte[] payload, SqlConnection sql, SqlTransaction transaction, DateTimeOffset now, CancellationToken token)
    {
        if (batch.Kind == "inventory" && InventoryChunkCodec.TryRead(payload, out InventoryChunk? inventory) && inventory!.BatchId == batch.BatchId)
        {
            await transaction.SaveAsync("staging", token);
            InventoryStageResult result = await new InventoryStageWriter(detectionTimeline, workWriter).StageAsync(sql, transaction, new(batch.AgentId, batch.DeviceId, batch.DeviceGeneration), inventory, now, token);
            if (result == InventoryStageResult.CapacityExceeded) throw new InvalidOperationException("Inventory staging is busy.");
            if (result is InventoryStageResult.Conflict or InventoryStageResult.Expired) await transaction.RollbackAsync("staging", token);
        }
        else if (batch.Kind == "integrity" && IntegrityChunkCodec.TryRead(payload, out IntegrityChunk? integrity) && integrity!.BatchId == batch.BatchId)
        {
            await transaction.SaveAsync("staging", token);
            IntegrityStageResult result = await new IntegrityStageWriter(detectionTimeline, yaraNotifier).StageAsync(sql, transaction, new(batch.AgentId, batch.DeviceId, batch.DeviceGeneration), integrity, now, token);
            if (result == IntegrityStageResult.CapacityExceeded) throw new InvalidOperationException("Integrity staging is busy.");
            if (result is IntegrityStageResult.Conflict or IntegrityStageResult.Expired) await transaction.RollbackAsync("staging", token);
        }
        else if (batch.Kind == "baseline" && BaselineBatchCodec.TryRead(payload, out BaselineBatch? baseline) && baseline!.BatchId == batch.BatchId)
        {
            if (!await new BaselineWriter().WriteAsync(sql, transaction, batch.AgentId, batch.DeviceId, batch.DeviceGeneration, baseline, now, token))
                throw new InvalidOperationException("Baseline batch rejected.");
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(sql,
                options => options.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.UseTransactionAsync(transaction, token);
            foreach (BaselineResult[]? items in baseline.Items.Chunk(8))
            {
                EventTimelineDelivery[] deliveries = items.Select(item => new EventTimelineDelivery(Guid.CreateVersion7(),
                    new EventTimelineEntry("baseline", now, batch.DeviceId, "device", $"安全基準檢查：{item.CheckId}",
                        $"版本 {item.RevisionId:D}；結果 {item.Outcome}", $"/devices/{batch.DeviceId:D}"))).ToArray();
                ServiceWork work = new(EventTimelineWork.BatchKind, JsonSerializer.Serialize(new EventTimelineBatch(deliveries)));
                await (workWriter ?? throw new InvalidOperationException("Timeline work writer is required."))
                    .WriteAsync(new(Guid.CreateVersion7(), work.Kind, work.Payload), db, token);
            }
        }
        else if (batch.Kind == "yara" && YaraResultBatchCodec.TryRead(payload, out YaraResultBatch? yara) && yara!.BatchId == batch.BatchId)
        {
            DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(sql,
                options => options.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)).Options;
            await using SecurityAnalysisDbContext db = new(options);
            await db.Database.UseTransactionAsync(transaction, token);
            Domain.YaraScan? scan = await db.YaraScans.FromSql($"SELECT * FROM [security].[YaraScans] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {batch.BatchId} AND [AgentId] = {batch.AgentId} AND [DeviceId] = {batch.DeviceId}").SingleOrDefaultAsync(token);
            if (scan is null || scan.Outcome is not null && scan.Outcome != (int)YaraScanOutcome.Cancelled)
                throw new InvalidOperationException("YARA result does not match a pending scan.");
            if (scan.Outcome is null)
            {
                scan.Outcome = (int)yara.Result.Outcome;
                scan.Output = yara.Result.Output; scan.Error = yara.Result.Error;
                scan.EngineVersion = yara.Result.EngineVersion;
                scan.OutputTruncated = yara.Result.OutputTruncated; scan.CompletedAt = yara.Result.CompletedAt;
                await db.SaveChangesAsync(token);
                bool matched = yara.Result.Outcome == YaraScanOutcome.Completed && !string.IsNullOrWhiteSpace(scan.Output);
                if (matched && notifications is not null)
                {
                    await notifications.WriteAsync(new(scan.Id, "yara", scan.CompletedAt.Value, "YARA rule matched",
                        $"Device: {scan.DeviceId:D}. Scan: {scan.Id:D}. Review matched files in Vigiloom.", ResourceId: scan.DeviceId),
                        sql, transaction, token);
                }
                await (timeline ?? throw new InvalidOperationException("Timeline writer is required."))
                    .RecordAsync(db, scan.Id, scan.DeviceId, scan.FilePath, scan.Outcome.Value, scan.CompletedAt.Value, token, matched);
            }
        }
        else throw new InvalidOperationException("Security batch type or identity does not match its payload.");
    }
}
