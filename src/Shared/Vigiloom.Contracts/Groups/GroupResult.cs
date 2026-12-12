namespace Vigiloom.Contracts.Groups;

public enum GroupResultStatus { Success, NotFound, Conflict, Invalid, Protected }
public sealed record GroupResult(GroupResultStatus Status, GroupDetails? Group = null, IReadOnlyDictionary<string, string[]>? Errors = null);
public sealed record DeviceGroupSummary(Guid Id, string Name);
public sealed record DeviceGroupPage(IReadOnlyList<DeviceGroupSummary> Items, int Page, int PageSize, int Total);

