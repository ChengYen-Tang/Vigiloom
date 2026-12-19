using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Layout;

// List filters have their own keys so that tab searches and pagination remain independent.
internal readonly record struct InventoryContext(string? Search, string? Filter, int Page)
{
    internal static InventoryContext Read(IQueryCollection query) => new(
        query["listSearch"].FirstOrDefault(), query["listFilter"].FirstOrDefault(),
        int.TryParse(query["listPage"], out int number) ? number : 1);

    internal string Detail(string path) => Append(path, "listSearch", "listFilter", "listPage");

    internal string Back(string path, Guid? group, string filterKey) =>
        Append(group is Guid id ? $"{path}?group={id:D}" : path, "search", filterKey, "page");

    private string Append(string path, string searchKey, string filterKey, string pageKey)
    {
        if (Search is { Length: > 0 and <= 100 }) path = QueryHelpers.AddQueryString(path, searchKey, Search);
        if (Filter is { Length: > 0 and <= 24 }) path = QueryHelpers.AddQueryString(path, filterKey, Filter);
        return Page > 1 ? QueryHelpers.AddQueryString(path, pageKey, Page.ToString()) : path;
    }
}
