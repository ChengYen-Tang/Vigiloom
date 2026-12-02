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
        RedirectHttpResult.IsLocalUrl(returnUrl) ? returnUrl! : "/workspace";

    public static string WithReturnUrl(string accountPath, string? returnUrl) =>
        RedirectHttpResult.IsLocalUrl(returnUrl)
            ? QueryHelpers.AddQueryString(accountPath, "ReturnUrl", returnUrl!)
            : accountPath;
}
