using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Layout;

/// <summary>Preserves the originating group when following related resource links.</summary>
public abstract class GroupContextPage : ComponentBase
{
    [SupplyParameterFromQuery(Name = "group")]
    public Guid? OriginGroup { get; set; }

    [SupplyParameterFromQuery(Name = "list")]
    public string? ListQuery { get; set; }

    protected bool FromList(string path) => ListQuery == path || ListQuery?.StartsWith(path + "?", StringComparison.Ordinal) == true;
    protected bool FromNotifications => FromList("/notifications") && Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult.IsLocalUrl(ListQuery);
    protected bool FromServiceList => FromList("/services") || FromList("/groups/ungrouped-services");

    protected string WithServiceOrigin(string path) =>
        OriginGroup is null && ListQuery is string origin && (FromServiceList || FromNotifications)
            ? QueryHelpers.AddQueryString(path, "list", origin)
            : InGroup(path);

    protected string InGroup(string path) => OriginGroup is { } id
        ? QueryHelpers.AddQueryString(path, "group", id.ToString("D"))
        : path;

    protected string WithDeviceOrigin(string path)
    {
        if (OriginGroup.HasValue) return InGroup(path);
        if (ListQuery is { Length: > 0 } origin && (origin[0] == '?' || FromList("/groups/ungrouped") || FromNotifications) &&
            (path.StartsWith("/devices/", StringComparison.Ordinal) ||
             path.StartsWith("/settings/publication/devices/", StringComparison.Ordinal)))
            return QueryHelpers.AddQueryString(path, "list", origin);
        return path;
    }
}
