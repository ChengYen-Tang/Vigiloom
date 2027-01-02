using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Inventory;

internal sealed class RuntimeQuery(IDbContextFactory<SecurityAnalysisDbContext> contexts)
{
    public async Task<RuntimePage> ReadAsync(Guid deviceId, Guid agentId, InventorySource source, string? search,
        string? state, string? protocol, int? port, int page, CancellationToken token, string? sort = null)
    {
        if (deviceId.Version != 7 || agentId.Version != 7 || page is < 1 or > InventoryChunkCodec.MaximumSnapshotItems / RuntimePage.PageSize ||
            search?.Length > 200 || source is not (InventorySource.HostProcesses or InventorySource.HostServices or InventorySource.HostListeners) ||
            state is not (null or "running" or "stopped" or "failed" or "other") || protocol is not (null or "tcp" or "udp") ||
            port is < 1 or > 65535 || !RuntimePage.AcceptsSort(source, sort)) throw new ArgumentException("Invalid runtime query.");

        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        // Account sources precede processes, then listeners. PID alone is unsafe after PID reuse.
        // An unreadable account or executable path does not invalidate the observed processes.
        // Keep CurrentGeneration as the complete baseline for change detection.
        IQueryable<byte[]> payloads = from current in db.InventorySources.AsNoTracking()
            where current.DeviceId == deviceId && current.AgentId == agentId &&
                (current.Source == source || source == InventorySource.HostListeners && current.Source == InventorySource.HostProcesses ||
                    source == InventorySource.HostProcesses && current.Source == InventorySource.HostListeners ||
                    source != InventorySource.HostServices && (current.Source == InventorySource.WindowsAccounts || current.Source == InventorySource.LinuxAccounts))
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
        List<RuntimeRow>? candidates = sort is null ? null : [];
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
                SelectPage();
                identities.AddListeners(chunk, items);
                continue;
            }
            if (chunk.Source != source) throw new InvalidDataException("Unexpected runtime source.");

            observed ??= chunk.ObservedAt;
            partial = chunk.Outcome == InventoryOutcome.Partial;
            if (sort is null && !filtered && total + chunk.Items.Count <= skip)
            {
                total += chunk.Items.Count;
                continue;
            }
            foreach (InventoryEntry entry in chunk.Items)
            {
                if (state != null && ServiceState(entry.ServiceStatus) != state ||
                    protocol != null && entry.Protocol != protocol || port != null && entry.Port != port) continue;

                RuntimeRow? listener = source == InventorySource.HostListeners ? identities.ListenerRow(entry) : null;
                uint? processId = listener?.Pid ?? entry.NumericId;
                string name = listener?.Name ?? entry.Name;
                if (!string.IsNullOrEmpty(search) && !name.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !(byPid && processId == pid) && entry.Address?.Contains(search, StringComparison.OrdinalIgnoreCase) != true) continue;

                total++;
                if (sort is null && (total <= skip || items.Count == RuntimePage.PageSize)) continue;
                (candidates ?? items).Add(listener ?? (source == InventorySource.HostProcesses
                    ? identities.ProcessRow(entry) : new(name, State: entry.ServiceStatus, Startup: entry.StartupMode)));
                if (sort is null && !filtered && source != InventorySource.HostProcesses && items.Count == RuntimePage.PageSize)
                    return Result(chunk.TotalItems);
            }
        }
        SelectPage();
        return Result(total);

        RuntimePage Result(int count)
        {
            if (source != InventorySource.HostServices) identities.ResolveParents(items);
            return new(items, count, observed)
            {
                AppliedSort = sort, IsPartial = partial,
                ListenersObservedAt = identities.ListenersAt, ListenersPartial = identities.ListenersPartial,
                ProcessesObservedAt = identities.ProcessesAt, ProcessesPartial = identities.ProcessesPartial
            };
        }

        // Listener chunks follow processes. Select once so only visible processes retain endpoints.
        void SelectPage()
        {
            if (candidates is null) return;
            token.ThrowIfCancellationRequested();
            items.AddRange(RuntimeOrdering.Sort(candidates, sort!).Skip(skip).Take(RuntimePage.PageSize));
            candidates = null;
        }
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
