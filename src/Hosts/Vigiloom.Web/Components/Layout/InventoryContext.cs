using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Layout;

// List filters have their own keys so that tab searches and pagination remain independent.
internal readonly record struct InventoryContext(string? Search, string? Filter, int Page, bool Archived = false, string? SettingsSearch = null)
{
    internal static InventoryContext Read(IQueryCollection query) => new(
        query["listSearch"].FirstOrDefault(), query["listFilter"].FirstOrDefault(),
        int.TryParse(query["listPage"], out int number) ? number : 1,
        query["listArchived"] == "true", query["settingsSearch"].FirstOrDefault());

    internal string Detail(string path)
    {
        string url = Append(path, "listSearch", "listFilter", "listPage");
        return Archived ? WithOrigin(QueryHelpers.AddQueryString(url, "listArchived", "true")) : url;
    }

    internal string DeviceListUrl(Guid? group) => Archived
        ? WithOrigin(Back("/devices/archived", group, "status"))
        : Back("/devices", group, "status");

    private string WithOrigin(string path) => SettingsSearch is { Length: <= 80 }
        ? QueryHelpers.AddQueryString(path, "settingsSearch", SettingsSearch) : path;

    internal string Back(string path, Guid? group, string filterKey) =>
        Append(group is Guid id ? $"{path}?group={id:D}" : path, "search", filterKey, "page");

    private string Append(string path, string searchKey, string filterKey, string pageKey)
    {
        if (Search is { Length: > 0 and <= 100 }) path = QueryHelpers.AddQueryString(path, searchKey, Search);
        if (Filter is { Length: > 0 and <= 24 }) path = QueryHelpers.AddQueryString(path, filterKey, Filter);
        return Page > 1 ? QueryHelpers.AddQueryString(path, pageKey, Page.ToString()) : path;
    }
}
