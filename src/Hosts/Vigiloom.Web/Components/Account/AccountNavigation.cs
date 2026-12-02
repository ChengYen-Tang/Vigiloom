using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;

namespace Vigiloom.Web.Components.Account;

internal static class AccountNavigation
{
    public static string ReturnDestination(string? returnUrl) =>
        RedirectHttpResult.IsLocalUrl(returnUrl) ? returnUrl! : "/workspace";

    public static string WithReturnUrl(string accountPath, string? returnUrl) =>
        RedirectHttpResult.IsLocalUrl(returnUrl)
            ? QueryHelpers.AddQueryString(accountPath, "ReturnUrl", returnUrl!)
            : accountPath;
}
