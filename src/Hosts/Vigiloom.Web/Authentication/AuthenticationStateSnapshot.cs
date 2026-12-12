using Microsoft.AspNetCore.Components.Authorization;

namespace Vigiloom.Web.Authentication;

internal static class AuthenticationStateSnapshot
{
    internal static Task<AuthenticationState> GetCurrentStateAsync(this AuthenticationStateProvider authentication)
    {
        // Server clients retrieve a fresh snapshot on every operation and don't retain it.
#pragma warning disable BL0013
        return authentication.GetAuthenticationStateAsync();
#pragma warning restore BL0013
    }
}
