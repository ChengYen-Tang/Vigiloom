using System.Net.Http.Json;
using System.Text.Json;

namespace Vigiloom.Web.Tests.Fixtures;

internal static class CookieApi
{
    internal static async Task UseAntiforgeryAsync(HttpClient client, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync("/api/v1/session/antiforgery", token);
        response.EnsureSuccessStatusCode();
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        client.DefaultRequestHeaders.Add("RequestVerificationToken", body.GetProperty("requestToken").GetString());
    }
}
