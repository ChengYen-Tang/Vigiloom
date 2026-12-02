using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Groups;

public abstract class GroupDirectoryPage : ComponentBase
{
    [SupplyParameterFromQuery(Name = "listSearch")] public string? ListSearch { get; set; }
    [SupplyParameterFromQuery(Name = "listPage")] public int ListPage { get; set; } = 1;

    protected string DirectoryUrl => WithQuery("/groups", "search", ListSearch, "page", ListPage);
    protected string FromDirectory(string path) => FromDirectory(path, ListSearch, ListPage);

    internal static string FromDirectory(string path, string? search, int page) =>
        WithQuery(path, "listSearch", search, "listPage", page);

    private static string WithQuery(string path, string searchKey, string? search, string pageKey, int page)
    {
        if (search is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(search))
            path = QueryHelpers.AddQueryString(path, searchKey, search);
        return page > 1 ? QueryHelpers.AddQueryString(path, pageKey, page.ToString(CultureInfo.InvariantCulture)) : path;
    }
}
