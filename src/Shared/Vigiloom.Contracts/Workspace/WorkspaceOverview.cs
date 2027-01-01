namespace Vigiloom.Contracts.Workspace;

public enum MonitoringChangeKind
{
    AgentFirstOnline, AgentInterrupted, AgentRecovered, PingOffline, PingRecovered,
    ServiceDegraded, ServiceUnhealthy, ServiceRecovered
}

public sealed record MonitoringChange(Guid Id, DateTimeOffset At, MonitoringChangeKind Kind, string Detail = "", string Name = "");

public sealed record MonitoringChangeQuery(Guid[] Ids, DateTimeOffset From, DateTimeOffset Until)
{
    public const int BatchSize = 250;
    public bool IsValid() => Ids is { Length: > 0 and <= BatchSize } && Ids.All(id => id.Version == 7) &&
        From > DateTimeOffset.MinValue && From < Until && Until - From <= TimeSpan.FromDays(1);
}

/// <summary>One monitoring observation; its time is specific to its source.</summary>
public sealed record WorkspaceItem(Guid Id, string Name, string Detail, string State, DateTimeOffset? ObservedAt, int Priority)
{
    public DateTimeOffset? LastTelemetryAt { get; init; }
    public bool TelemetryUnavailable { get; init; }
}

public sealed record WorkspaceSection(int Total, int Attention, IReadOnlyList<WorkspaceItem> Items, bool Unavailable = false)
{
    public int? Affected { get; init; }
    public int? Healthy { get; init; }
    public IReadOnlyList<MonitoringChange> RecentChanges { get; init; } = [];
    public bool ChangesUnavailable { get; init; }
}
public sealed record WorkspaceGroup(Guid Id, string Name, int DeviceCount = 0, int ServiceCount = 0);
public sealed record WorkspaceOverview(WorkspaceSection Ping, WorkspaceSection Agents, WorkspaceSection Services,
    IReadOnlyList<WorkspaceGroup> Groups, bool GroupsUnavailable, DateTimeOffset GeneratedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OverviewInsights? Insights { get; init; }
}

public interface IWorkspaceOverviewClient
{
    Task<WorkspaceOverview?> GetAsync(CancellationToken cancellationToken = default, Guid? groupId = null, bool includeGroups = true);

    Task<WorkspaceOverview?> GetDashboardAsync(Guid? groupId, int hours, CancellationToken token) =>
        GetAsync(token, groupId, includeGroups: false);
}
