using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Account;

internal static class AccountNavigation
{
    public static string ManagementPage(int? page, Guid? accountId = null)
    {
        string path = accountId is Guid id ? $"/account/manage/{id:D}" : "/account/manage";
        return page is > 1 ? QueryHelpers.AddQueryString(path, "page", page.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) : path;
    }

    public static string ReturnDestination(string? returnUrl) =>
        RedirectHttpResult.IsLocalUrl(returnUrl) ? returnUrl! : "/";

    public static string WithReturnUrl(string accountPath, string? returnUrl) =>
        RedirectHttpResult.IsLocalUrl(returnUrl)
            ? QueryHelpers.AddQueryString(accountPath, "ReturnUrl", returnUrl!)
            : accountPath;

    public static async Task<string> AfterSignOutAsync(string? returnUrl,
        IServiceProvider services, CancellationToken token)
    {
        if (!RedirectHttpResult.IsLocalUrl(returnUrl) || !returnUrl!.StartsWith('/')) return "/";
        string[] parts = returnUrl.Split('?', 2);
        string path = parts[0].TrimEnd('/').ToLowerInvariant();
        if (path is not ("" or "/workspace" or "/devices" or "/services")) return "/";
        if (path.Length == 0) path = "/";
        Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(parts.Length == 2 ? parts[1] : null);
        if (path is "/" or "/workspace" && query.GetValueOrDefault("hours").ToString() == "1")
            path = QueryHelpers.AddQueryString(path, "hours", "1");
        if (Guid.TryParse(query.GetValueOrDefault("group").ToString(), out Guid group) &&
            await services.GetRequiredService<Vigiloom.Contracts.Publishing.IPublicStatusClient>().GroupAsync(group, token) is not null)
            path = QueryHelpers.AddQueryString(path, "group", group.ToString("D"));
        return path;
    }
}
