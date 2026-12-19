using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Security.Application.Inventory;

/// <summary>Reads private, bounded inventory data for a resolved device and Agent identity.</summary>
public sealed class InventoryQuery(IDbContextFactory<SecurityAnalysisDbContext> contexts)
{
    public async Task<NetworkInventorySnapshot?> GetNetworkAsync(Guid deviceId, Guid agentId, long deviceGeneration, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        InventorySnapshot? snapshot = await db.InventorySnapshots.AsNoTracking()
            .Where(item => item.DeviceId == deviceId && item.AgentId == agentId && item.DeviceGeneration == deviceGeneration &&
                item.Source == InventorySource.HostNetwork && item.Status == InventorySnapshotStatus.Complete)
            .OrderByDescending(item => item.Generation).FirstOrDefaultAsync(token);
        if (snapshot is null) return null;
        InventoryChunk[] chunks = await InventoryPublication.ReadVerifiedAsync(db, snapshot, token)
            ?? throw new InvalidOperationException("Could not read a complete network inventory.");
        IEnumerable<InventoryEntry> entries = chunks.SelectMany(chunk => chunk.Items);
        ILookup<string?, string> addresses = entries.Where(entry => entry.ResourceType == "address")
            .ToLookup(entry => entry.ParentKey, entry => entry.Address!, StringComparer.Ordinal);
        const string prefix = "interface:";
        NetworkAdapterInfo[] adapters = entries.Where(entry => entry.ResourceType == "interface" && entry.HardwareType != "Loopback" &&
                entry.Key.StartsWith(prefix, StringComparison.Ordinal) && entry.Key.Length - prefix.Length is > 0 and <= 256)
            .Select(entry => new NetworkAdapterInfo(entry.Key[prefix.Length..], entry.Name, entry.MacAddress,
                addresses[entry.Key].Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()))
            .OrderBy(adapter => adapter.Id, StringComparer.Ordinal).ToArray();
        return new(snapshot.Generation, adapters);
    }

    public async Task<InventorySoftwarePage> GetSoftwareAsync(Guid deviceId, Guid agentId, InventorySource? source,
        string? search, int page, CancellationToken token)
    {
        if (deviceId.Version != 7 || agentId.Version != 7 || page is < 1 or > 1000 || search?.Length is > 200 ||
            source is not (null or InventorySource.WindowsSoftware32 or InventorySource.WindowsSoftware64 or InventorySource.LinuxDpkg or InventorySource.LinuxRpm))
            throw new ArgumentException("Invalid software inventory query.");

        const int pageSize = 15;
        int skip = (page - 1) * pageSize;
        List<InventorySoftwareItem> items = new(pageSize);
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<byte[]> payloads = from state in db.InventorySources.AsNoTracking()
            join chunk in db.InventoryChunks.AsNoTracking() on
                 new { state.AgentId, state.Source, state.CurrentGeneration } equals
                 new { chunk.AgentId, chunk.Source, CurrentGeneration = (long?)chunk.Generation }
            where state.AgentId == agentId && state.DeviceId == deviceId &&
                 (state.Source == InventorySource.WindowsSoftware64 || state.Source == InventorySource.WindowsSoftware32 ||
                  state.Source == InventorySource.LinuxDpkg || state.Source == InventorySource.LinuxRpm) &&
                 (source == null || state.Source == source)
            orderby state.Source descending, chunk.ChunkIndex
            select chunk.Payload;
        await foreach (byte[] payload in payloads.AsAsyncEnumerable().WithCancellation(token))
        {
            if (!InventoryChunkCodec.TryRead(payload, out InventoryChunk? chunk) || chunk is null)
                throw new InvalidDataException("The saved inventory chunk is invalid.");
            foreach (InventoryEntry item in chunk.Items)
            {
                if (!string.IsNullOrEmpty(search) && !item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                if (skip > 0) { skip--; continue; }
                if (items.Count == pageSize) return new(items, true);
                items.Add(new(chunk.Source, item.Name, item.Version, item.Architecture));
            }
        }
        return new(items, false);
    }

    public async Task<int?> GetPendingUpdatesAsync(Guid deviceId, Guid agentId, CancellationToken token)
    {
        if (deviceId.Version != 7 || agentId.Version != 7) throw new ArgumentException("Invalid patch inventory query.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<byte[]> payloads = from state in db.InventorySources.AsNoTracking()
            join snapshot in db.InventorySnapshots.AsNoTracking() on
                new { state.AgentId, state.Source, Generation = state.LastAttemptGeneration } equals
                new { snapshot.AgentId, snapshot.Source, Generation = (long?)snapshot.Generation }
            join chunk in db.InventoryChunks.AsNoTracking() on
                new { snapshot.AgentId, snapshot.Source, snapshot.Generation } equals
                new { chunk.AgentId, chunk.Source, chunk.Generation }
            where state.AgentId == agentId && state.DeviceId == deviceId && state.Source == InventorySource.WindowsUpdate
                && snapshot.DeviceId == state.DeviceId && snapshot.DeviceGeneration == state.DeviceGeneration
                && (snapshot.Generation == state.CurrentGeneration ||
                    snapshot.Status == Domain.Inventory.InventorySnapshotStatus.Partial && snapshot.Outcome == InventoryOutcome.Partial)
            select chunk.Payload;
        int? count = null;
        await foreach (byte[] payload in payloads.AsAsyncEnumerable().WithCancellation(token))
        {
            if (!InventoryChunkCodec.TryRead(payload, out InventoryChunk? chunk) || chunk is null)
                throw new InvalidDataException("The saved patch inventory chunk is invalid.");
            if (chunk.Items.Count > 0)
                count = count.GetValueOrDefault() + chunk.Items.Count(item => item.UpdateInstalled == false);
        }
        return count;
    }

    public async Task<DeviceInventoryView> GetAsync(Guid deviceId, Guid? agentId, CancellationToken token)
    {
        if (agentId is null) return new(deviceId, null, []);
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        InventorySourceView[] sources = await (from state in db.InventorySources.AsNoTracking()
            join snapshot in db.InventorySnapshots.AsNoTracking() on
                new { state.AgentId, state.Source, Generation = state.CurrentGeneration } equals
                new { snapshot.AgentId, snapshot.Source, Generation = (long?)snapshot.Generation } into current
            from snapshot in current.DefaultIfEmpty()
            join attempt in db.InventorySnapshots.AsNoTracking() on
                new { state.AgentId, state.Source, Generation = state.LastAttemptGeneration } equals
                new { attempt.AgentId, attempt.Source, Generation = (long?)attempt.Generation } into attempts
            from attempt in attempts.DefaultIfEmpty()
            where state.AgentId == agentId && state.DeviceId == deviceId
            orderby state.Source
            select new InventorySourceView(state.Source, state.LastAttemptAt, state.LastOutcome,
                (InventoryCompletion?)state.LastStatus, state.LastRejectionReason, state.LastCompleteAt,
                snapshot == null ? null : snapshot.SnapshotId, snapshot == null ? null : snapshot.ObservedAt,
                snapshot == null ? null : snapshot.ChunkCount, snapshot == null ? null : snapshot.TotalItems,
                attempt != null && attempt.Source > InventorySource.HostVolumes && attempt.Status == Domain.Inventory.InventorySnapshotStatus.Partial && attempt.Outcome == InventoryOutcome.Partial ? attempt.SnapshotId : null,
                attempt != null && attempt.Source > InventorySource.HostVolumes && attempt.Status == Domain.Inventory.InventorySnapshotStatus.Partial && attempt.Outcome == InventoryOutcome.Partial ? attempt.ObservedAt : null,
                attempt != null && attempt.Source > InventorySource.HostVolumes && attempt.Status == Domain.Inventory.InventorySnapshotStatus.Partial && attempt.Outcome == InventoryOutcome.Partial ? attempt.ChunkCount : null,
                attempt != null && attempt.Source > InventorySource.HostVolumes && attempt.Status == Domain.Inventory.InventorySnapshotStatus.Partial && attempt.Outcome == InventoryOutcome.Partial ? attempt.TotalItems : null,
                attempt == null ? null : attempt.PartialReason)).ToArrayAsync(token);
        return new(deviceId, agentId, sources);
    }

    public async Task<InventorySnapshotChunkView?> GetChunkAsync(Guid deviceId, Guid agentId, InventorySource source,
        Guid snapshotId, int chunkIndex, CancellationToken token)
    {
        if (!Enum.IsDefined(source) || snapshotId.Version != 7 || chunkIndex is < 0 or >= InventoryChunkCodec.MaximumChunks)
            throw new ArgumentException("Invalid inventory snapshot query.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        byte[]? payload = await (from state in db.InventorySources.AsNoTracking()
            join snapshot in db.InventorySnapshots.AsNoTracking() on
                new { state.AgentId, state.Source } equals new { snapshot.AgentId, snapshot.Source }
            join chunk in db.InventoryChunks.AsNoTracking() on
                new { snapshot.AgentId, snapshot.Source, snapshot.Generation } equals new { chunk.AgentId, chunk.Source, chunk.Generation }
            where state.AgentId == agentId && state.DeviceId == deviceId && state.Source == source &&
                snapshot.SnapshotId == snapshotId && chunk.ChunkIndex == chunkIndex &&
                (snapshot.Generation == state.CurrentGeneration ||
                 state.Source > InventorySource.HostVolumes && snapshot.Generation == state.LastAttemptGeneration &&
                 snapshot.Status == Domain.Inventory.InventorySnapshotStatus.Partial && snapshot.Outcome == InventoryOutcome.Partial)
            select chunk.Payload).SingleOrDefaultAsync(token);
        if (payload is null) return null;
        if (!InventoryChunkCodec.TryRead(payload, out InventoryChunk? parsed) || parsed!.SnapshotId != snapshotId ||
            parsed.Source != source || parsed.ChunkIndex != chunkIndex)
            throw new InvalidDataException("The saved inventory chunk is invalid.");
        return new(parsed.SnapshotId, parsed.Source, parsed.ObservedAt, parsed.ChunkIndex, parsed.ChunkCount, parsed.Items);
    }
}
