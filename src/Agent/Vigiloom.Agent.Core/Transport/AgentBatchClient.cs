using System.Net;
using System.Net.Http.Headers;
using System.IO.Compression;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;

namespace Vigiloom.Agent.Core.Transport;

/// <summary>Sends an already persisted batch; only a confirmed central commit removes it locally.</summary>
public sealed class AgentBatchClient(HttpClient http, TimeProvider clock)
{
    private readonly Lock gate = new();
    private AgentSettingsOwner? deferredOwner;
    private long? deferredSince;
    private AgentSettingsOwner? deferredYaraOwner;
    private long? deferredYaraSince;
    private AgentSettingsOwner? deferredYaraStartOwner;
    private long? deferredYaraStartSince;
    private AgentSettingsOwner? restoredOwner;

    // These snapshots supersede one another. A disconnected host must not queue old VM ownership.
    public async Task<BatchSendResult> SendMachinesAsync(IdentityVault vault, AgentSettingsOwner owner, VmBatch batch, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(new Uri(owner.Server));
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null || identity.AgentId != owner.AgentId)
            return mismatch ? BatchSendResult.ServerMismatch : BatchSendResult.NotRegistered;
        string credential = $"vla_{owner.AgentId:D}.{identity.MachineSecret}";
        byte[] payload = batch.Encode();
        using MemoryStream? compressed = await CompressIfUsefulAsync(payload, token);
        using HttpResponseMessage response = await SendAsync(expected, credential, payload, compressed, token);
        return response.StatusCode switch
        {
            HttpStatusCode.NoContent => BatchSendResult.Delivered,
            HttpStatusCode.BadRequest when !SupportsSchema(response, VmBatch.Version) => BatchSendResult.Deferred,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => BatchSendResult.Unauthorized,
            _ => BatchSendResult.Retry
        };
    }

    public async Task<BatchSendOutcome> SendNextAsync(IdentityVault vault, Uri server, CancellationToken token)
    {
        Uri expected = IdentityClient.NormalizeServer(server);
        (IdentityState? identity, bool mismatch) = await IdentityClient.ReadRegisteredAsync(vault, expected, token);
        if (identity is null) return new(mismatch ? BatchSendResult.ServerMismatch : BatchSendResult.NotRegistered);
        Guid id = identity.AgentId!.Value;
        DurableBatchQueue queue = new(vault, id);
        AgentSettingsOwner owner = new(id, expected.AbsoluteUri, vault.StateDirectory);
        if (restoredOwner != owner)
        {
            await queue.RestoreBaselineAfterUpgradeAsync(token);
            restoredOwner = owner;
        }
        bool skipBaseline = ShouldDeferBaseline(owner);
        bool skipYara = ShouldDeferYara(owner);
        bool skipYaraStart = ShouldDeferYaraStart(owner);
        QueuedBatch? pending = await queue.PeekAsync(token, skipBaseline ? BaselineBatchCodec.SchemaVersion : null,
            skipYara ? Vigiloom.Contracts.Agent.Security.YaraResultBatchCodec.SchemaVersion : null,
            skipYaraStart ? Vigiloom.Contracts.Agent.Security.YaraStartBatchCodec.SchemaVersion : null);
        if (pending is null) return new(skipBaseline || skipYara || skipYaraStart ? BatchSendResult.Deferred : BatchSendResult.NoPendingBatch);
        if (!MatchesQueueEntry(pending, out int schemaVersion, out AgentLogBatch? logs))
        {
            await queue.QuarantineAsync(pending.BatchId, QueueRejection.InvalidLocalBatch, token);
            return new(BatchSendResult.InvalidLocalBatch);
        }
        string credential = $"vla_{id:D}.{identity.MachineSecret}";
        byte[]? packed = logs is null ? null : WindowsEventBatch.Pack(logs, pending.Payload);
        byte[] payload = packed ?? pending.Payload;
        using MemoryStream? compressed = await CompressIfUsefulAsync(payload, token);
        using HttpResponseMessage first = await SendAsync(expected, credential, payload, compressed, token, packed is not null);
        // Older platforms explicitly reject Content-Encoding. Retry the same stored bytes
        // uncompressed instead of treating their 415 as a permanent batch rejection.
        HttpResponseMessage? fallbackResponse = null;
        if ((compressed is not null || packed is not null) && first.StatusCode == HttpStatusCode.UnsupportedMediaType)
        {
            token.ThrowIfCancellationRequested();
            fallbackResponse = await SendAsync(expected, credential, pending.Payload, null, token);
        }
        using HttpResponseMessage? fallback = fallbackResponse;
        HttpResponseMessage? response = fallback ?? first;
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            await queue.AcknowledgeAsync(pending.BatchId, token);
            return new(BatchSendResult.Delivered);
        }
        // Older servers can reject a newer valid schema with 400. Preserve its bytes
        // until the server explicitly advertises that schema.
        bool unknownSchema = schemaVersion > 1 && response.StatusCode == HttpStatusCode.BadRequest && !SupportsSchema(response, schemaVersion);
        if (unknownSchema && schemaVersion == BaselineBatchCodec.SchemaVersion) DeferBaseline(owner);
        if (unknownSchema && schemaVersion == Vigiloom.Contracts.Agent.Security.YaraResultBatchCodec.SchemaVersion)
            lock (gate) { deferredYaraOwner = owner; deferredYaraSince = clock.GetTimestamp(); }
        if (unknownSchema && schemaVersion == Vigiloom.Contracts.Agent.Security.YaraStartBatchCodec.SchemaVersion)
            lock (gate) { deferredYaraStartOwner = owner; deferredYaraStartSince = clock.GetTimestamp(); }
        BatchSendResult status = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => BatchSendResult.Unauthorized,
            HttpStatusCode.BadRequest when unknownSchema => BatchSendResult.Retry,
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.Gone or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType => BatchSendResult.Rejected,
            _ => BatchSendResult.Retry
        };
        if (status == BatchSendResult.Rejected)
        {
            QueueRejection reason = response.StatusCode switch
            {
                HttpStatusCode.BadRequest => QueueRejection.BadRequest,
                HttpStatusCode.Conflict => QueueRejection.Conflict,
                HttpStatusCode.Gone => QueueRejection.Expired,
                HttpStatusCode.RequestEntityTooLarge => QueueRejection.PayloadTooLarge,
                HttpStatusCode.UnsupportedMediaType => QueueRejection.UnsupportedMediaType,
                _ => throw new InvalidOperationException("Unexpected permanent batch response.")
            };
            await queue.QuarantineAsync(pending.BatchId, reason, token);
        }
        RetryConditionHeaderValue? retry = response.Headers.RetryAfter;
        TimeSpan? delay = retry?.Delta ?? (retry?.Date is { } date ? date - clock.GetUtcNow() : (TimeSpan?)null);
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        return new(status, delay);
    }

    private bool ShouldDeferBaseline(AgentSettingsOwner owner)
    {
        lock (gate)
        {
            if (deferredOwner != owner || deferredSince is null || clock.GetElapsedTime(deferredSince.Value) >= TimeSpan.FromMinutes(5))
            {
                deferredOwner = null;
                deferredSince = null;
                return false;
            }
            return true;
        }
    }

    private void DeferBaseline(AgentSettingsOwner owner)
    {
        lock (gate) { deferredOwner = owner; deferredSince = clock.GetTimestamp(); }
    }

    private bool ShouldDeferYara(AgentSettingsOwner owner)
    {
        lock (gate)
        {
            if (deferredYaraOwner != owner || deferredYaraSince is null || clock.GetElapsedTime(deferredYaraSince.Value) >= TimeSpan.FromMinutes(5))
            {
                deferredYaraOwner = null;
                deferredYaraSince = null;
                return false;
            }
            return true;
        }
    }

    private static bool SupportsSchema(HttpResponseMessage response, int schemaVersion) =>
        response.Headers.TryGetValues(AgentMetricBatchCodec.SupportedSchemaHeader, out IEnumerable<string>? values) &&
        values.SelectMany(value => value.Split(',')).Any(value => string.Equals(value.Trim(), schemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

    private bool ShouldDeferYaraStart(AgentSettingsOwner owner)
    {
        lock (gate)
        {
            if (deferredYaraStartOwner != owner || deferredYaraStartSince is null || clock.GetElapsedTime(deferredYaraStartSince.Value) >= TimeSpan.FromMinutes(5))
            {
                deferredYaraStartOwner = null;
                deferredYaraStartSince = null;
                return false;
            }
            return true;
        }
    }

    internal static bool MatchesQueueEntry(QueuedBatch pending, out int schemaVersion) =>
        MatchesQueueEntry(pending, out schemaVersion, out _);

    private static bool MatchesQueueEntry(QueuedBatch pending, out int schemaVersion, out AgentLogBatch? logs)
    {
        logs = null;
        schemaVersion = AgentBatchCodec.SchemaVersion;
        int? leadingSchema = AgentBatchCodec.ReadLeadingSchemaVersion(pending.Payload);
        if ((leadingSchema is null or AgentBatchCodec.SchemaVersion) && AgentBatchCodec.TryRead(pending.Payload, out AgentBatch? runtime))
            return runtime!.BatchId == pending.BatchId && runtime.EnqueuedAt == pending.EnqueuedAt && runtime.Items.Count == pending.RecordCount;
        if ((leadingSchema is null or AgentMetricBatchCodec.SchemaVersion) && AgentMetricBatchCodec.TryRead(pending.Payload, out AgentMetricBatch? metrics))
        {
            schemaVersion = AgentMetricBatchCodec.SchemaVersion;
            return metrics!.BatchId == pending.BatchId && metrics.EnqueuedAt == pending.EnqueuedAt && metrics.Items.Count == pending.RecordCount;
        }
        if ((leadingSchema is null or AgentLogBatchCodec.SchemaVersion) && AgentLogBatchCodec.TryRead(pending.Payload, out logs))
        {
            schemaVersion = AgentLogBatchCodec.SchemaVersion;
            return logs!.BatchId == pending.BatchId && logs.EnqueuedAt == pending.EnqueuedAt && logs.Items.Count == pending.RecordCount;
        }
        if ((leadingSchema is null || InventoryChunkCodec.SupportsVersion(leadingSchema.Value)) &&
            InventoryChunkCodec.TryRead(pending.Payload, out InventoryChunk? inventory))
        {
            schemaVersion = inventory!.SchemaVersion;
            // A completed empty source still occupies one bounded queue record.
            return inventory!.BatchId == pending.BatchId && inventory.EnqueuedAt == pending.EnqueuedAt &&
                Math.Max(1, inventory.Items.Count) == pending.RecordCount;
        }
        if ((leadingSchema is null or IntegrityChunkCodec.SchemaVersion) &&
            IntegrityChunkCodec.TryRead(pending.Payload, out IntegrityChunk? integrity))
        {
            schemaVersion = integrity!.SchemaVersion;
            return integrity.BatchId == pending.BatchId && integrity.EnqueuedAt == pending.EnqueuedAt &&
                Math.Max(1, integrity.Items.Count) == pending.RecordCount;
        }
        if ((leadingSchema is null or BaselineBatchCodec.SchemaVersion) &&
            BaselineBatchCodec.TryRead(pending.Payload, out BaselineBatch? baseline))
        {
            schemaVersion = BaselineBatchCodec.SchemaVersion;
            return baseline!.BatchId == pending.BatchId && baseline.EnqueuedAt == pending.EnqueuedAt &&
                baseline.Items.Count == pending.RecordCount;
        }
        if (Vigiloom.Contracts.Agent.Security.YaraResultBatchCodec.TryRead(pending.Payload, out Contracts.Agent.Security.YaraResultBatch? yara))
        {
            schemaVersion = Vigiloom.Contracts.Agent.Security.YaraResultBatchCodec.SchemaVersion;
            return yara!.BatchId == pending.BatchId && yara.EnqueuedAt == pending.EnqueuedAt && pending.RecordCount == 1;
        }
        if (Vigiloom.Contracts.Agent.Security.YaraStartBatchCodec.TryRead(pending.Payload, out Contracts.Agent.Security.YaraStartBatch? yaraStart))
        {
            schemaVersion = Vigiloom.Contracts.Agent.Security.YaraStartBatchCodec.SchemaVersion;
            return yaraStart!.BatchId == pending.BatchId && yaraStart.EnqueuedAt == pending.EnqueuedAt && pending.RecordCount == 1;
        }
        return false;
    }

    private static async Task<MemoryStream?> CompressIfUsefulAsync(byte[] payload, CancellationToken token)
    {
        if (payload.Length < 1024) return null;
        MemoryStream compressed = new();
        try
        {
            await using (GZipStream gzip = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
                await gzip.WriteAsync(payload, token);
            if (compressed.Length >= payload.Length) { compressed.Dispose(); return null; }
            return compressed;
        }
        catch { compressed.Dispose(); throw; }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri server, string credential, byte[] payload, MemoryStream? compressed, CancellationToken token, bool packed = false)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(server, "api/v1/agent/batches"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Content = compressed is null ? new ByteArrayContent(payload) :
            new ByteArrayContent(compressed.GetBuffer(), 0, checked((int)compressed.Length));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (packed) request.Content.Headers.ContentEncoding.Add(WindowsEventBatch.Coding);
        if (compressed is not null) request.Content.Headers.ContentEncoding.Add("gzip");
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }
}

public enum BatchSendResult { NoPendingBatch, Delivered, NotRegistered, ServerMismatch, Unauthorized, Retry, Rejected, InvalidLocalBatch, Deferred }
public readonly record struct BatchSendOutcome(BatchSendResult Status, TimeSpan? RetryAfter = null);
