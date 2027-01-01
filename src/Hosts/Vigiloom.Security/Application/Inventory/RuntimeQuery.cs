using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Inventory;

internal sealed class RuntimeQuery(IDbContextFactory<SecurityAnalysisDbContext> contexts)
{
    public async Task<RuntimePage> ReadAsync(Guid deviceId, Guid agentId, InventorySource source, string? search,
        string? state, string? protocol, int? port, int page, CancellationToken token)
    {
        if (deviceId.Version != 7 || agentId.Version != 7 || page is < 1 or > InventoryChunkCodec.MaximumSnapshotItems / RuntimePage.PageSize ||
            search?.Length > 200 || source is not (InventorySource.HostProcesses or InventorySource.HostServices or InventorySource.HostListeners) ||
            state is not (null or "running" or "stopped" or "failed" or "other") || protocol is not (null or "tcp" or "udp") ||
            port is < 1 or > 65535) throw new ArgumentException("Invalid runtime query.");

        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        // Account sources precede processes, then listeners. PID alone is unsafe after PID reuse.
        // An unreadable account or executable path does not invalidate the observed processes.
        // Keep CurrentGeneration as the complete baseline for change detection.
        IQueryable<byte[]> payloads = from current in db.InventorySources.AsNoTracking()
            where current.DeviceId == deviceId && current.AgentId == agentId &&
                (current.Source == source || source == InventorySource.HostListeners && current.Source == InventorySource.HostProcesses ||
                    source == InventorySource.HostProcesses && (current.Source == InventorySource.HostListeners ||
                        current.Source == InventorySource.WindowsAccounts || current.Source == InventorySource.LinuxAccounts))
            let generation = (current.Source == InventorySource.HostProcesses || current.Source == InventorySource.HostListeners) &&
                current.LastStatus == InventorySnapshotStatus.Partial && current.LastOutcome == InventoryOutcome.Partial
                ? current.LastAttemptGeneration : current.CurrentGeneration
            join chunk in db.InventoryChunks.AsNoTracking() on
                new { current.AgentId, current.Source, generation } equals
                new { chunk.AgentId, chunk.Source, generation = (long?)chunk.Generation }
            orderby current.Source, chunk.ChunkIndex
            select chunk.Payload;

        RuntimeIdentities identities = new();
        List<RuntimeRow> items = new(RuntimePage.PageSize);
        int total = 0, skip = (page - 1) * RuntimePage.PageSize;
        DateTimeOffset? observed = null;
        bool partial = false;
        bool filtered = !string.IsNullOrEmpty(search) || state != null || protocol != null || port.HasValue;
        bool byPid = uint.TryParse(search, out uint pid);
        await foreach (byte[] payload in payloads.AsAsyncEnumerable().WithCancellation(token))
        {
            if (!InventoryChunkCodec.TryRead(payload, out InventoryChunk? chunk) || chunk is null)
                throw new InvalidDataException("Invalid runtime snapshot.");
            if (chunk.Source is InventorySource.WindowsAccounts or InventorySource.LinuxAccounts)
            {
                identities.AddAccounts(chunk);
                continue;
            }
            if (chunk.Source == InventorySource.HostProcesses)
            {
                identities.AddProcesses(chunk);
                if (source == InventorySource.HostListeners) continue;
            }
            if (source == InventorySource.HostProcesses && chunk.Source == InventorySource.HostListeners)
            {
                identities.AddListeners(chunk);
                continue;
            }
            if (chunk.Source != source) throw new InvalidDataException("Unexpected runtime source.");

            observed ??= chunk.ObservedAt;
            partial = chunk.Outcome == InventoryOutcome.Partial;
            if (!filtered && total + chunk.Items.Count <= skip)
            {
                total += chunk.Items.Count;
                continue;
            }
            foreach (InventoryEntry entry in chunk.Items)
            {
                if (state != null && ServiceState(entry.ServiceStatus) != state ||
                    protocol != null && entry.Protocol != protocol || port != null && entry.Port != port) continue;

                uint? processId = entry.NumericId;
                string name = entry.Name;
                if (source == InventorySource.HostListeners)
                {
                    processId = (uint?)entry.OwningProcessId;
                    name = identities.OwnerName(entry) ?? "";
                }
                if (!string.IsNullOrEmpty(search) && !name.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !(byPid && processId == pid) && entry.Address?.Contains(search, StringComparison.OrdinalIgnoreCase) != true) continue;

                if (total++ < skip || items.Count == RuntimePage.PageSize) continue;
                if (source == InventorySource.HostProcesses)
                {
                    items.Add(identities.ProcessRow(entry));
                    continue;
                }
                items.Add(new(name, processId, entry.OwningProcessStartedAt, entry.ServiceStatus, entry.StartupMode,
                    entry.Protocol, entry.Address, entry.Port));
                if (!filtered && items.Count == RuntimePage.PageSize) return new(items, chunk.TotalItems, observed) { IsPartial = partial };
            }
        }
        if (source == InventorySource.HostProcesses) identities.ResolveParents(items);
        return new(items, total, observed) { IsPartial = partial, ListenersObservedAt = identities.ListenersAt,
            ListenersPartial = identities.ListenersPartial };
    }

    private static string ServiceState(string? state)
    {
        Span<char> buffer = stackalloc char["INACTIVE".Length];
        int length = state.AsSpan().ToUpperInvariant(buffer);
        if (length < 0) return "other";
        ReadOnlySpan<char> normalized = buffer[..length];
        return normalized switch
        {
            "RUNNING" or "ACTIVE" => "running",
            "STOPPED" or "INACTIVE" => "stopped",
            "FAILED" => "failed",
            _ => "other"
        };
    }
}
