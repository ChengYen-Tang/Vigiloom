using System.Text.Json.Serialization;

namespace Vigiloom.Contracts.Groups;

public sealed record GroupInput(string? Name, string? Description, string? Version = null)
{
    public bool? IsPublic { get; init; }
}
public sealed record GroupDetails(Guid Id, string Name, string? Description, int DeviceCount, int ArchivedDeviceCount, int ServiceCount,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string Version, bool IsSelf = false)
{
    public bool IsPublic { get; init; }
}
public sealed record DeviceGroupOption(Guid Id, string Name, bool IsMember);
public sealed record GroupPage(IReadOnlyList<GroupDetails> Items, int Page, int PageSize, int Total);
public sealed record GroupDevice(Guid Id, string Name, string Address, bool DeepMonitoring, bool Enabled, bool IsMember);
public sealed record GroupDevicePage(IReadOnlyList<GroupDevice> Items, int Page, int PageSize, int Total);
public sealed record GroupService(Guid Id, string Name, string Environment, bool IsMember);
public sealed record GroupServicePage(IReadOnlyList<GroupService> Items, int Page, int PageSize, int Total);
/// <summary>A monitoring overview page. Older Resources instances provide a total instead of a continuation flag.</summary>
public sealed record GroupServiceOverviewPage(IReadOnlyList<GroupService> Items, int Page, int PageSize,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasMore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Total = null)
{
    public const int MaximumPageSize = 5 * GroupLimits.PageSize;

    public bool HasNextPage() => HasMore ?? (Total.HasValue && (long)Page * PageSize < Total.Value);
    public int NextPage() => Page + PageSize / GroupLimits.PageSize;
}
public sealed record GroupMembershipChange(string? Version, Guid[]? Add, Guid[]? Remove);
public sealed record GroupVersionRequest(string? Version);
public sealed record ServiceGroupLink(Guid Id, string Name);
public sealed record ServiceGroupLinkPage(IReadOnlyList<ServiceGroupLink> Items, bool HasMore);
