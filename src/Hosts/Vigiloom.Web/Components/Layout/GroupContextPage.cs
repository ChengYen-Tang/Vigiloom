using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Layout;

/// <summary>Preserves the originating group when following related resource links.</summary>
public abstract class GroupContextPage : ComponentBase
{
    [SupplyParameterFromQuery(Name = "group")]
    public Guid? OriginGroup { get; set; }

    protected string InGroup(string path) => OriginGroup is { } id
        ? QueryHelpers.AddQueryString(path, "group", id.ToString("D"))
        : path;
}
