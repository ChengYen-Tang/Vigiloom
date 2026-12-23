namespace Vigiloom.Contracts.Agent.Inventory;

public sealed record RuntimePage(IReadOnlyList<RuntimeRow> Items, int Total, DateTimeOffset? ObservedAt)
{
    public const int PageSize = 20;
    public bool IsPartial { get; init; }
}

public sealed record RuntimeRow(string Name, uint? Pid = null, DateTimeOffset? StartedAt = null,
    string? State = null, string? Startup = null, string? Protocol = null, string? Address = null, int? Port = null);
