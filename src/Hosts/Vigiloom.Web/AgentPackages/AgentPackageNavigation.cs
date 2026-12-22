using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Web.Components.Layout;

namespace Vigiloom.Web.AgentPackages;

internal sealed record AgentPackageNavigation(Guid? Device, Guid? Group, string? List, int? Page = null, int? Releases = null)
{
    public InventoryContext Inventory { get; init; }
    public string? SettingsSearch { get; init; }
    public bool Rollback { get; init; }
    public bool FromHost { get; init; }

    public static AgentPackageNavigation Read(IQueryCollection query) => new(
        Guid.TryParse(query["device"], out Guid device) ? device : null,
        Guid.TryParse(query["group"], out Guid group) ? group : null,
        query["list"].ToString(),
        ReadPage(query["page"]),
        ReadPage(query["releases"]))
    {
        SettingsSearch = query.ContainsKey("settingsSearch") ? query["settingsSearch"].ToString() : null,
        Inventory = InventoryContext.Read(query),
        Rollback = bool.TryParse(query["rollback"], out bool rollback) && rollback,
        FromHost = query["from"] == "host"
    };

    public string Url(string path = "/settings/agent-packages", string? download = null, string? remove = null) =>
        Inventory.Detail(QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["settingsSearch"] = SettingsSearch,
            ["page"] = Page?.ToString(CultureInfo.InvariantCulture),
            ["releases"] = Releases?.ToString(CultureInfo.InvariantCulture),
            ["device"] = Device?.ToString("D"),
            ["group"] = Device.HasValue ? Group?.ToString("D") : null,
            ["list"] = Device.HasValue ? DeviceList : null,
            ["from"] = Device.HasValue && FromHost ? "host" : null,
            ["rollback"] = Device.HasValue && !FromHost && Rollback ? "true" : null,
            ["download"] = download,
            ["remove"] = remove
        }));

    public string? ReturnUrl => Device is Guid device
        ? Inventory.Detail(QueryHelpers.AddQueryString(FromHost ? $"/devices/{device:D}?tab=agent" : $"/devices/{device:D}/agent-version", new Dictionary<string, string?>
        {
            ["group"] = Group?.ToString("D"),
            ["list"] = DeviceList,
            ["rollback"] = !FromHost && Rollback ? "true" : null
        }))
        : null;

    private string? DeviceList => !Group.HasValue && List is { Length: > 0 } list &&
        (list.StartsWith('?') || list is "/groups/ungrouped" or "/notifications" ||
         list.StartsWith("/groups/ungrouped?", StringComparison.Ordinal) || list.StartsWith("/notifications?", StringComparison.Ordinal))
        ? list : null;

    private static int? ReadPage(string? value) => int.TryParse(value, CultureInfo.InvariantCulture, out int page) && page > 0 ? page : null;
}
