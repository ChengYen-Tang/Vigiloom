using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.AgentPackages;

internal sealed record AgentPackageNavigation(Guid? Device, Guid? Group, string? List, int? Page = null, int? Releases = null)
{
    public static AgentPackageNavigation Read(IQueryCollection query) => new(
        Guid.TryParse(query["device"], out Guid device) ? device : null,
        Guid.TryParse(query["group"], out Guid group) ? group : null,
        query["list"].ToString(),
        ReadPage(query["page"]),
        ReadPage(query["releases"]));

    public string Url(string path = "/settings/agent-packages", string? download = null, string? remove = null) =>
        QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["page"] = Page?.ToString(CultureInfo.InvariantCulture),
            ["releases"] = Releases?.ToString(CultureInfo.InvariantCulture),
            ["device"] = Device?.ToString("D"),
            ["group"] = Device.HasValue ? Group?.ToString("D") : null,
            ["list"] = Device.HasValue ? DeviceList : null,
            ["download"] = download,
            ["remove"] = remove
        });

    public string? VersionUrl => Device is Guid device
        ? QueryHelpers.AddQueryString($"/devices/{device:D}/agent-version", new Dictionary<string, string?>
        {
            ["group"] = Group?.ToString("D"),
            ["list"] = DeviceList
        })
        : null;

    private string? DeviceList => !Group.HasValue && List is { Length: > 0 } list &&
        (list.StartsWith('?') || list is "/groups/ungrouped" or "/notifications" ||
         list.StartsWith("/groups/ungrouped?", StringComparison.Ordinal) || list.StartsWith("/notifications?", StringComparison.Ordinal))
        ? list : null;

    private static int? ReadPage(string? value) => int.TryParse(value, CultureInfo.InvariantCulture, out int page) && page > 0 ? page : null;
}
