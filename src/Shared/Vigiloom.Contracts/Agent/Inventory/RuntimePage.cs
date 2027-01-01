namespace Vigiloom.Contracts.Agent.Inventory;

public sealed record RuntimePage(IReadOnlyList<RuntimeRow> Items, int Total, DateTimeOffset? ObservedAt)
{
    public const int PageSize = 20;
    public bool IsPartial { get; init; }
    public string? AppliedSort { get; init; }
    public DateTimeOffset? ProcessesObservedAt { get; init; }
    public bool? ProcessesPartial { get; init; }
    public DateTimeOffset? ListenersObservedAt { get; init; }
    public bool? ListenersPartial { get; init; }

    public static bool AcceptsSort(InventorySource source, string? sort)
    {
        if (sort is null) return true;
        string field = sort.StartsWith('-') ? sort[1..] : sort;
        return source switch
        {
            InventorySource.HostProcesses => field is "name" or "pid" or "account" or "cpu" or "memory" or "started",
            InventorySource.HostServices => field is "name" or "state" or "startup",
            InventorySource.HostListeners => field is "port" or "protocol" or "address" or "name" or "pid" or "account",
            _ => false
        };
    }
}

public sealed record RuntimeRow(string Name, uint? Pid = null, DateTimeOffset? StartedAt = null,
    string? State = null, string? Startup = null, string? Protocol = null, string? Address = null, int? Port = null,
    int? ParentProcessId = null, string? ParentName = null, string? RunAs = null, string? AccountName = null,
    string? ExecutablePath = null, ProcessUsage? Usage = null, IReadOnlyList<RuntimeListener>? Listeners = null);

public sealed record RuntimeListener(string Protocol, string Address, int Port);
