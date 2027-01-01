namespace Vigiloom.Contracts.Agent.Inventory;

public sealed record RuntimePage(IReadOnlyList<RuntimeRow> Items, int Total, DateTimeOffset? ObservedAt)
{
    public const int PageSize = 20;
    public bool IsPartial { get; init; }
    public DateTimeOffset? ListenersObservedAt { get; init; }
    public bool? ListenersPartial { get; init; }
}

public sealed record RuntimeRow(string Name, uint? Pid = null, DateTimeOffset? StartedAt = null,
    string? State = null, string? Startup = null, string? Protocol = null, string? Address = null, int? Port = null,
    int? ParentProcessId = null, string? ParentName = null, string? RunAs = null, string? AccountName = null,
    string? ExecutablePath = null, ProcessUsage? Usage = null, IReadOnlyList<RuntimeListener>? Listeners = null);

public sealed record RuntimeListener(string Protocol, string Address, int Port);
