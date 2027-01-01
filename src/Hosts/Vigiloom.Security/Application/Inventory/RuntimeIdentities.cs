using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security.Application.Inventory;

/// <summary>Resolve identities within one device and Agent, retaining endpoints only for the requested page.</summary>
internal sealed class RuntimeIdentities
{
    private readonly Dictionary<uint, (DateTimeOffset Started, string Name)?> processes = [];
    private readonly Dictionary<string, string?> accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<(uint, DateTimeOffset), List<RuntimeListener>> listeners = [];
    public DateTimeOffset? ListenersAt { get; private set; }
    public bool? ListenersPartial { get; private set; }

    public void AddAccounts(InventoryChunk chunk)
    {
        foreach (InventoryEntry account in chunk.Items)
        {
            string key = chunk.Source == InventorySource.WindowsAccounts ? account.Key : $"uid:{account.NumericId}";
            if (!accounts.TryAdd(key, account.Name)) accounts[key] = null;
        }
    }

    public void AddProcesses(InventoryChunk chunk)
    {
        foreach (InventoryEntry process in chunk.Items)
            if (process is { NumericId: uint pid, ProcessStartedAt: DateTimeOffset start } &&
                !processes.TryAdd(pid, (start, process.Name))) processes[pid] = null;
    }

    public string? OwnerName(InventoryEntry listener) =>
        listener.OwningProcessId is int pid && pid > 0 && processes.GetValueOrDefault((uint)pid) is { } process &&
        listener.OwningProcessStartedAt == process.Started ? process.Name : null;

    public RuntimeRow ProcessRow(InventoryEntry entry)
    {
        List<RuntimeListener> endpoints = [];
        listeners.TryAdd((entry.NumericId!.Value, entry.ProcessStartedAt!.Value), endpoints);
        return new(entry.Name, entry.NumericId, entry.ProcessStartedAt, ParentProcessId: entry.ParentProcessId,
            RunAs: entry.RunAs, AccountName: entry.RunAs is null ? null : accounts.GetValueOrDefault(entry.RunAs),
            ExecutablePath: entry.ExecutablePath, Usage: entry.Usage, Listeners: endpoints);
    }

    public void AddListeners(InventoryChunk chunk)
    {
        ListenersAt = chunk.ObservedAt;
        ListenersPartial = chunk.Outcome == InventoryOutcome.Partial;
        foreach (InventoryEntry item in chunk.Items)
            if (item.OwningProcessId is int pid && pid > 0 && item.OwningProcessStartedAt is { } started &&
                listeners.TryGetValue(((uint)pid, started), out List<RuntimeListener>? endpoints) && OwnerName(item) is not null)
                endpoints.Add(new(item.Protocol!, item.Address!, item.Port!.Value));
    }

    public void ResolveParents(List<RuntimeRow> rows)
    {
        for (int index = 0; index < rows.Count; index++)
        {
            RuntimeRow row = rows[index];
            string? name = row.ParentProcessId is int id && id > 0 && row.Pid != id &&
                processes.GetValueOrDefault((uint)id) is { } parent && parent.Started < row.StartedAt ? parent.Name : null;
            rows[index] = row with { ParentName = name, Listeners = ListenersAt is null ? null : row.Listeners };
        }
    }
}
