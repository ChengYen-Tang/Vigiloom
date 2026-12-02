using Microsoft.AspNetCore.Components;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Web.Client.Components.HostMonitoring;

public sealed record MetricSelection(HostMetricSeries Series, AgentMetricKind Kind, int Hours, int Page)
{
    public string Link(NavigationManager navigation, Guid deviceId, Guid? group, bool edit, string? deviceListQuery = null)
    {
        string path = $"/devices/{deviceId:D}" + (edit ? "/metric-threshold" : "#host-monitoring");
        return navigation.GetUriWithQueryParameters(navigation.ToAbsoluteUri(path).AbsoluteUri, new Dictionary<string, object?>
        {
            ["tab"] = edit ? null : "metrics", ["group"] = group, ["agentId"] = Series.AgentId,
            ["kind"] = (int)Kind, ["source"] = Series.Source, ["dimension"] = Series.Dimension,
            ["hours"] = Hours, ["page"] = Page, ["list"] = group.HasValue ? null : deviceListQuery
        });
    }
}
