using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Stores runtime or metric batches with their durable receipt.</summary>
public sealed class HostObservationReceiver(IDbContextFactory<HostMonitoringDbContext> contexts, TimeProvider clock,
    IHostLogSink? logs = null, IHostSecurityWorkWriter? security = null)
{
    private static readonly Func<HostMonitoringDbContext, Guid, Guid, IAsyncEnumerable<ReceiptLookup>> FindReceipt =
        EF.CompileAsyncQuery((HostMonitoringDbContext db, Guid agentId, Guid batchId) =>
            from _ in db.Database.SqlQueryRaw<int>("SELECT 1 AS [Value]")
            from inbox in db.InboxStates.Where(x => x.Id == agentId).DefaultIfEmpty()
            from previous in db.ReceivedBatches.Where(x => x.AgentId == agentId && x.BatchId == batchId).DefaultIfEmpty()
            select new ReceiptLookup(inbox, previous == null ? null : previous.Digest,
                previous != null && EF.Property<bool>(previous, "PendingDelivery")));

    public async Task<BatchReceiptStatus> ReceiveAsync(RegisteredAgentIdentity identity, ReadOnlyMemory<byte> payload, CancellationToken token) =>
        (await ReceiveDetailedAsync(identity, payload, token)).Status;

    public async Task<BatchReceiptResult> ReceiveDetailedAsync(RegisteredAgentIdentity identity, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        Guid agentId = identity.AgentId;
        if (agentId.Version != 7) return BatchReceiptStatus.Unauthorized;
        IReadOnlyList<AgentRuntimeMessage>? runtimeItems = null;
        IReadOnlyList<AgentMetricPoint>? metricItems = null;
        AgentLogBatch? logBatch = null;
        InventoryChunk? inventory = null;
        YaraStartBatch? yaraStart = null;
        string? securityKind = null;
        int securityItems = 0;
        Guid batchId;
        DateTimeOffset enqueuedAt;
        int? schemaVersion = AgentBatchCodec.ReadLeadingSchemaVersion(payload.Span);
        if ((schemaVersion is null or AgentBatchCodec.SchemaVersion) && AgentBatchCodec.TryRead(payload.Span, out AgentBatch? runtime))
        {
            batchId = runtime!.BatchId;
            enqueuedAt = runtime.EnqueuedAt;
            runtimeItems = runtime.Items;
        }
        else if ((schemaVersion is null or AgentMetricBatchCodec.SchemaVersion) && AgentMetricBatchCodec.TryRead(payload.Span, out AgentMetricBatch? metrics))
        {
            batchId = metrics!.BatchId;
            enqueuedAt = metrics.EnqueuedAt;
            metricItems = metrics.Items;
        }
        else if ((schemaVersion is null or AgentLogBatchCodec.SchemaVersion) && AgentLogBatchCodec.TryRead(payload.Span, out logBatch))
        {
            if (logs is null) return BatchReceiptStatus.CapacityExceeded;
            batchId = logBatch!.BatchId;
            enqueuedAt = logBatch.EnqueuedAt;
        }
        else if (InventoryChunkCodec.TryRead(payload.Span, out inventory))
        {
            if (security is null) return BatchReceiptStatus.CapacityExceeded;
            batchId = inventory!.BatchId;
            enqueuedAt = inventory.EnqueuedAt;
            securityItems = Math.Max(1, inventory.Items.Count);
            securityKind = "inventory";
        }
        else if (IntegrityChunkCodec.TryRead(payload.Span, out IntegrityChunk? integrity))
        {
            if (security is null) return BatchReceiptStatus.CapacityExceeded;
            batchId = integrity!.BatchId;
            enqueuedAt = integrity.EnqueuedAt;
            securityItems = Math.Max(1, integrity.Items.Count);
            securityKind = "integrity";
        }
        else if (BaselineBatchCodec.TryRead(payload.Span, out BaselineBatch? baseline))
        {
            if (security is null) return BatchReceiptStatus.CapacityExceeded;
            batchId = baseline!.BatchId;
            enqueuedAt = baseline.EnqueuedAt;
            securityItems = baseline.Items.Count;
            securityKind = "baseline";
        }
        else if (YaraStartBatchCodec.TryRead(payload.Span, out yaraStart))
        {
            if (security is null) return BatchReceiptStatus.CapacityExceeded;
            batchId = yaraStart!.BatchId;
            enqueuedAt = yaraStart.EnqueuedAt;
            securityItems = 1;
        }
        else if (YaraResultBatchCodec.TryRead(payload.Span, out YaraResultBatch? yara))
        {
            if (security is null) return BatchReceiptStatus.CapacityExceeded;
            batchId = yara!.BatchId;
            enqueuedAt = yara.EnqueuedAt;
            securityItems = 1;
            securityKind = "yara";
        }
        else return BatchReceiptStatus.Invalid;

        byte[]? digest = SHA256.HashData(payload.Span);
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        if (!await AgentDeviceLock.AcquireReceiptForDeviceAsync(db, agentId, identity.DeviceId, token))
            return BatchReceiptStatus.Unauthorized;
        ReceiptLookup lookup = await FindReceipt(db, agentId, batchId).SingleAsync(token);
        HostInboxState? state = lookup.State;
        if (state is not null && (state.DeviceId != identity.DeviceId || state.DeviceGeneration != identity.DeviceGeneration))
            return BatchReceiptStatus.Unauthorized;
        if (lookup.Digest is { } priorDigest)
        {
            if (!CryptographicOperations.FixedTimeEquals(priorDigest, digest)) return BatchReceiptStatus.Conflict;
            if (!lookup.PendingDelivery) return BatchReceiptStatus.AlreadyAccepted;
            if (logBatch is null) return BatchReceiptStatus.Conflict;
            await transaction.CommitAsync(token);
            return await DeliverLogAsync(identity, logBatch, digest, token);
        }

        ReplayAdmission policy = await ReadReplayAdmissionAsync(db, token);
        bool enforce = policy.Phase == AgentReplayPhase.Enforced;
        DateTimeOffset policyTime = policy.Now;
        async Task<BatchReceiptStatus> RejectAsync(BatchReceiptStatus status, AgentReplayIssue issue, bool advanceClock)
        {
            state ??= db.InboxStates.Add(new HostInboxState { Id = agentId, DeviceId = identity.DeviceId, DeviceGeneration = identity.DeviceGeneration }).Entity;
            if (advanceClock && (state.ReplayClockFloor is null || policyTime > state.ReplayClockFloor)) state.ReplayClockFloor = policyTime;
            state.LastReplayIssue = issue;
            state.LastReplayIssueAt = policyTime;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return status;
        }
        if (state?.ReplayClockFloor is { } floor && policyTime < floor ||
            policy.ActivatedAt is { } activated && policyTime < activated ||
            policy.EnforcedAt is { } enforced && policyTime < enforced ||
            policy.CleanupCutoverAt is { } cutover && policyTime < cutover ||
            policy.InboxSettingsChangedAt is { } changed && policyTime < changed)
            return await RejectAsync(BatchReceiptStatus.ClockUncertain, AgentReplayIssue.ClockUncertain, false);
        if (state?.ReplayCleanedBefore is not null && policy.Phase != AgentReplayPhase.Enforced)
            return await RejectAsync(BatchReceiptStatus.ClockUncertain, AgentReplayIssue.ClockUncertain, false);
        if (enforce)
        {
            int window = Math.Max(policy.ReplayWindowSeconds, policy.PreviousWindow ?? 0);
            BatchReceiptStatus? rejection = AgentReplayWindow.Classify(enqueuedAt, policyTime, TimeSpan.FromSeconds(window),
                TimeSpan.FromSeconds(AgentInboxPolicyLimits.FutureSkewSeconds), state?.ReplayCleanedBefore);
            if (rejection is { } reason)
                return await RejectAsync(reason, reason == BatchReceiptStatus.Expired ? AgentReplayIssue.Expired : AgentReplayIssue.TimestampAhead, true);
        }

        Guid[] ids = runtimeItems is not null ? runtimeItems.Select(item => item.MessageId).ToArray() :
            metricItems is not null ? metricItems.Select(item => item.MessageId).ToArray() :
            logBatch is not null ? logBatch.Items.Select(item => item.MessageId).ToArray() : [];
        // Complete receipt benchmarks favored an array parameter from 64 items.
        bool useArrayParameter = ids.Length >= 64;
        IQueryable<RuntimeObservation> existingRuntime = db.RuntimeObservations.AsNoTracking().Where(x => x.AgentId == agentId &&
            (useArrayParameter ? EF.Parameter(ids).Contains(x.MessageId) : ids.Contains(x.MessageId)));
        // The default plan can scan metric history when selecting every column for replay comparison.
        IQueryable<HostMetric> existingMetrics = (metricItems is not null && useArrayParameter
            ? db.HostMetrics.FromSqlRaw("""
                SELECT metric.* FROM OPENJSON(@ids) WITH (Id uniqueidentifier '$') AS requested
                INNER JOIN [agent].[HostMetrics] AS metric
                    WITH (FORCESEEK (IX_HostMetrics_AgentId_MessageId (AgentId, MessageId)))
                    ON metric.AgentId = @agentId AND metric.MessageId = requested.Id
                """, new SqlParameter("@ids", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(ids) },
                new SqlParameter("@agentId", SqlDbType.UniqueIdentifier) { Value = agentId })
            : db.HostMetrics.Where(x => x.AgentId == agentId &&
                (useArrayParameter ? EF.Parameter(ids).Contains(x.MessageId) : ids.Contains(x.MessageId)))).AsNoTracking();
        IQueryable<Guid> existingLogs = db.HostLogMessageIds.AsNoTracking().Where(x => x.AgentId == agentId &&
            (useArrayParameter ? EF.Parameter(ids).Contains(x.MessageId) : ids.Contains(x.MessageId))).Select(x => x.MessageId);
        HashSet<Guid> duplicates = [];
        if (runtimeItems is not null)
        {
            if (await existingMetrics.Select(x => x.MessageId).Concat(existingLogs).AnyAsync(token)) return BatchReceiptStatus.Conflict;
            Dictionary<Guid, RuntimeObservation> runtimes = await existingRuntime.ToDictionaryAsync(x => x.MessageId, token);
            foreach (AgentRuntimeMessage item in runtimeItems)
            {
                if (!runtimes.TryGetValue(item.MessageId, out RuntimeObservation? found)) continue;
                if (!found.Matches(item))
                    return BatchReceiptStatus.Conflict;
                duplicates.Add(item.MessageId);
            }
        }
        else if (metricItems is not null)
        {
            if (await existingRuntime.Select(x => x.MessageId).Concat(existingLogs).AnyAsync(token)) return BatchReceiptStatus.Conflict;
            Dictionary<Guid, HostMetric> points = await existingMetrics.ToDictionaryAsync(x => x.MessageId, token);
            foreach (AgentMetricPoint item in metricItems)
            {
                if (!points.TryGetValue(item.MessageId, out HostMetric? found)) continue;
                if (!found.Matches(item))
                    return BatchReceiptStatus.Conflict;
                duplicates.Add(item.MessageId);
            }
        }
        else if (logBatch is not null)
        {
            if (await existingRuntime.Select(x => x.MessageId).Concat(existingMetrics.Select(x => x.MessageId)).AnyAsync(token))
                return BatchReceiptStatus.Conflict;
            duplicates = (await existingLogs.ToArrayAsync(token)).ToHashSet();
        }

        long receiptCount;
        long receiptBytes;
        if (policy.CleanupCutoverAt is not null && state?.InboxReceiptCount is { } count && state.InboxReceiptPayloadBytes is { } bytes)
            (receiptCount, receiptBytes) = (count, bytes);
        else
            (receiptCount, receiptBytes) = await AgentReceiptUsage.ReadAsync(db, agentId, token);
        if (receiptCount >= AgentBatchReceiver.MaximumRetainedBatchesPerAgent ||
            payload.Length > AgentBatchReceiver.MaximumRetainedBytesPerAgent - receiptBytes)
            return BatchReceiptStatus.CapacityExceeded;

        DateTimeOffset now = clock.GetUtcNow();
        state ??= db.InboxStates.Add(new HostInboxState { Id = agentId, DeviceId = identity.DeviceId, DeviceGeneration = identity.DeviceGeneration }).Entity;
        ReceivedBatch receipt = new(agentId, batchId, digest, enqueuedAt, now, securityKind is null && yaraStart is null ? ids.Length : securityItems, payload.Length,
            policyTime, policyTime.AddDays(policy.ReceiptRetentionDays));
        db.ReceivedBatches.Add(receipt);
        if (logBatch is not null) db.Entry(receipt).Property("PendingDelivery").CurrentValue = true;
        if (runtimeItems is not null)
        {
            for (int i = 0; i < runtimeItems.Count; i++)
                if (!duplicates.Contains(runtimeItems[i].MessageId)) db.RuntimeObservations.Add(new RuntimeObservation(agentId, batchId, i, runtimeItems[i], now));
        }
        else if (metricItems is not null)
        {
            for (int i = 0; i < metricItems.Count; i++)
                if (!duplicates.Contains(metricItems[i].MessageId)) db.HostMetrics.Add(new HostMetric(agentId, batchId, i, metricItems[i], now));
        }
        else if (logBatch is not null)
        {
            foreach (AgentLogRecord? item in logBatch.Items)
                if (!duplicates.Contains(item.MessageId)) db.HostLogMessageIds.Add(new HostLogMessageId { AgentId = agentId, MessageId = item.MessageId, ReceivedAt = now });
        }
        HostSecurityBatch? securityBatch = null;
        if (securityKind is not null)
        {
            securityBatch = new() { AgentId = agentId, BatchId = batchId, DeviceId = identity.DeviceId,
                DeviceGeneration = identity.DeviceGeneration, Kind = securityKind, Payload = payload.ToArray(), ReceivedAt = now };
            if (inventory is not null) await security!.WriteInventoryAsync(db, securityBatch, inventory, token);
            db.HostSecurityBatches.Add(securityBatch);
        }
        if (logBatch is null)
        {
            // The last accepted batch uses the receipt's database-generated RowId to break timestamp ties.
            await db.SaveChangesAsync(token);
            state.RecordCommittedBatch(receipt);
        }
        state.ReplayClockFloor = policyTime;
        state.LastReplayIssue = null;
        state.LastReplayIssueAt = null;
        if (policy.CleanupCutoverAt is not null)
        {
            state.InboxReceiptCount = checked(receiptCount + 1);
            state.InboxReceiptPayloadBytes = checked(receiptBytes + payload.Length);
        }
        await db.SaveChangesAsync(token);
        if (securityBatch is not null && inventory is null)
            await security!.WriteAsync(db, new HostSecurityBatchReady(agentId, batchId, identity.DeviceId, identity.DeviceGeneration, securityBatch.Kind), token);
        if (yaraStart is not null)
            await security!.WriteStartAsync(db, new YaraScanStarted(yaraStart.ScanId, agentId, identity.DeviceId, yaraStart.EnqueuedAt), token);
        await transaction.CommitAsync(token);
        return logBatch is null ? BatchReceiptStatus.Accepted : await DeliverLogAsync(identity, logBatch, digest, token);
    }

    private async Task<BatchReceiptResult> DeliverLogAsync(RegisteredAgentIdentity identity, AgentLogBatch batch, byte[] digest, CancellationToken token)
    {
        LogReceipt result = await logs!.ReceiveAsync(identity, batch, token);
        if (result.Status != LogReceiptStatus.Accepted)
            return result.Status switch
            {
                LogReceiptStatus.Conflict => BatchReceiptStatus.Conflict,
                LogReceiptStatus.Invalid => BatchReceiptStatus.Invalid,
                LogReceiptStatus.RateLimited => new BatchReceiptResult(BatchReceiptStatus.RateLimited, result.RetryAfter),
                LogReceiptStatus.BatchTooLarge => BatchReceiptStatus.LogBatchTooLarge,
                _ => BatchReceiptStatus.CapacityExceeded
            };
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await AgentDeviceLock.AcquireReceiptAsync(db, identity.AgentId, token);
        ReceivedBatch? receipt = await db.ReceivedBatches.SingleOrDefaultAsync(x => x.AgentId == identity.AgentId && x.BatchId == batch.BatchId, token);
        if (receipt is null) return BatchReceiptStatus.Expired;
        if (!CryptographicOperations.FixedTimeEquals(receipt.Digest, digest)) return BatchReceiptStatus.Conflict;
        db.Entry(receipt).Property("PendingDelivery").CurrentValue = false;
        HostInboxState state = await db.InboxStates.SingleAsync(x => x.Id == identity.AgentId, token);
        state.RecordCommittedBatch(receipt);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return BatchReceiptStatus.Accepted;
    }

    private static async Task<ReplayAdmission> ReadReplayAdmissionAsync(HostMonitoringDbContext db, CancellationToken token)
    {
        // Use separate SQL statements so the clock is sampled after acquiring the policy lock.
        // HOLDLOCK keeps the policy and its previous windows consistent until the receipt commits.
        ReplayAdmission[] policy = await db.Database.SqlQuery<ReplayAdmission>($"""
            DECLARE @policyId uniqueidentifier, @phase int, @activatedAt datetimeoffset(7), @enforcedAt datetimeoffset(7),
                    @cutoverAt datetimeoffset(7), @changedAt datetimeoffset(7), @window int, @retentionDays int;
            SELECT @policyId = [Id], @phase = [Phase], @activatedAt = [ActivatedAt], @enforcedAt = [EnforcedAt],
                   @cutoverAt = [CleanupCutoverAt], @changedAt = [InboxSettingsChangedAt],
                   @window = [ReplayWindowSeconds], @retentionDays = [ReceiptRetentionDays]
            FROM [agent].[ReplayPolicies] WITH (HOLDLOCK) WHERE [Scope] = 1;

            DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
            SELECT @phase AS [Phase], @activatedAt AS [ActivatedAt], @enforcedAt AS [EnforcedAt],
                   @cutoverAt AS [CleanupCutoverAt], @changedAt AS [InboxSettingsChangedAt], @window AS [ReplayWindowSeconds],
                   @retentionDays AS [ReceiptRetentionDays], @now AS [Now],
                   CASE WHEN @phase = {(int)AgentReplayPhase.Enforced} THEN (
                       SELECT MAX([WindowSeconds]) FROM [agent].[ReplayGenerations]
                       WHERE [PolicyId] = @policyId AND [ValidThrough] >= @now
                   ) END AS [PreviousWindow]
            WHERE @policyId IS NOT NULL;
            """).ToArrayAsync(token);
        return policy.Single();
    }

    private sealed record ReceiptLookup(HostInboxState? State, byte[]? Digest, bool PendingDelivery);
    private sealed record ReplayAdmission(AgentReplayPhase Phase, DateTimeOffset? ActivatedAt, DateTimeOffset? EnforcedAt,
        DateTimeOffset? CleanupCutoverAt, DateTimeOffset? InboxSettingsChangedAt, int ReplayWindowSeconds,
        int ReceiptRetentionDays, DateTimeOffset Now, int? PreviousWindow);
}
