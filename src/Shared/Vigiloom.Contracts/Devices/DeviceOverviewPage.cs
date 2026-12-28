using System.Text.Json.Serialization;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Devices;

/// <summary>Device fields needed by the monitoring overview, with the current Agent binding when available.</summary>
public sealed record DeviceOverviewItem(Guid Id, string Name, string Address, IReadOnlyList<string> AdditionalTargets,
    bool DeepMonitoring, bool Enabled, byte[] Version, DeviceAgentOverview? Agent = null, bool IsEsxi = false);

/// <summary>A bounded page of monitoring devices. Earlier Resources instances return pagination totals.</summary>
public sealed record DeviceOverviewPage(IReadOnlyList<DeviceOverviewItem> Items, int Page, int PageSize,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasMore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Total = null)
{
    public const int MaximumPageSize = 250;

    public bool HasNextPage() => HasMore ?? (Total.HasValue && (long)Page * PageSize < Total.Value);
}
