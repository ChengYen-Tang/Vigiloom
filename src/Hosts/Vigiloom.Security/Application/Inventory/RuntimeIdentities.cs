using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security.Application.Inventory;

/// <summary>Resolve identities within one device and Agent, retaining endpoints only for the requested page.</summary>
internal sealed class RuntimeIdentities
{
    private sealed record ProcessIdentity(DateTimeOffset Started, string Name, int? ParentId, string? RunAs, string? Path);
    private readonly Dictionary<uint, ProcessIdentity?> processes = [];
    private readonly Dictionary<string, string?> accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<(uint, DateTimeOffset), List<RuntimeListener>> listeners = [];
    public DateTimeOffset? ListenersAt { get; private set; }
    public bool? ListenersPartial { get; private set; }
    public DateTimeOffset? ProcessesAt { get; private set; }
    public bool? ProcessesPartial { get; private set; }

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
        ProcessesAt = chunk.ObservedAt;
        ProcessesPartial = chunk.Outcome == InventoryOutcome.Partial;
        foreach (InventoryEntry process in chunk.Items)
            if (process is { NumericId: uint pid, ProcessStartedAt: DateTimeOffset start } &&
                !processes.TryAdd(pid, new(start, process.Name, process.ParentProcessId, process.RunAs, process.ExecutablePath))) processes[pid] = null;
    }

    private ProcessIdentity? Owner(InventoryEntry listener) =>
        listener.OwningProcessId is int pid && pid > 0 && processes.GetValueOrDefault((uint)pid) is { } process &&
        listener.OwningProcessStartedAt == process.Started ? process : null;

    public RuntimeRow ListenerRow(InventoryEntry entry)
    {
        ProcessIdentity? owner = Owner(entry);
        return new(owner?.Name ?? "", (uint?)entry.OwningProcessId, entry.OwningProcessStartedAt, Protocol: entry.Protocol,
            Address: entry.Address, Port: entry.Port, ParentProcessId: owner?.ParentId, RunAs: owner?.RunAs,
            AccountName: owner?.RunAs is string account ? accounts.GetValueOrDefault(account) : null,
            ExecutablePath: owner?.Path);
    }

    public RuntimeRow ProcessRow(InventoryEntry entry)
    {
        return new(entry.Name, entry.NumericId, entry.ProcessStartedAt, ParentProcessId: entry.ParentProcessId,
            RunAs: entry.RunAs, AccountName: entry.RunAs is null ? null : accounts.GetValueOrDefault(entry.RunAs),
            ExecutablePath: entry.ExecutablePath, Usage: entry.Usage);
    }

    public void AddListeners(InventoryChunk chunk, List<RuntimeRow> page)
    {
        if (ListenersAt is null)
            foreach (RuntimeRow row in page)
                listeners.TryAdd((row.Pid!.Value, row.StartedAt!.Value), []);
        ListenersAt = chunk.ObservedAt;
        ListenersPartial = chunk.Outcome == InventoryOutcome.Partial;
        foreach (InventoryEntry item in chunk.Items)
            if (item.OwningProcessId is int pid && pid > 0 && item.OwningProcessStartedAt is { } started &&
                listeners.TryGetValue(((uint)pid, started), out List<RuntimeListener>? endpoints) && Owner(item) is not null)
                endpoints.Add(new(item.Protocol!, item.Address!, item.Port!.Value));
    }

    public void ResolveParents(List<RuntimeRow> rows)
    {
        for (int index = 0; index < rows.Count; index++)
        {
            RuntimeRow row = rows[index];
            string? name = row.ParentProcessId is int id && id > 0 && row.Pid != id &&
                processes.GetValueOrDefault((uint)id) is { } parent && parent.Started < row.StartedAt ? parent.Name : null;
            rows[index] = row with { ParentName = name, Listeners = ListenersAt is null ? null :
                listeners.GetValueOrDefault((row.Pid!.Value, row.StartedAt!.Value)) };
        }
    }
}
