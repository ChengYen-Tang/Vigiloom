using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Mcp;

internal sealed class TokenAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IHttpClientFactory clients) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpToken";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string header = Request.Headers.Authorization.ToString();
        if (header.Length != 91 || !header.StartsWith("Bearer vlg_", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        CancellationToken token = Context.RequestAborted;
        using HttpClient client = clients.CreateClient(SchemeName);
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/mcp-credentials/validate",
            new VerifyApiCredentialRequest(header[7..]), token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return AuthenticateResult.Fail("Invalid MCP credential.");
        response.EnsureSuccessStatusCode();
        VerifiedApiCredentialResponse? verified = await response.Content.ReadFromJsonAsync<VerifiedApiCredentialResponse>(cancellationToken: token);
        if (verified is null || verified.Id.Version != 7) return AuthenticateResult.Fail("Invalid MCP credential.");
        ClaimsIdentity identity = new([
            new Claim(ClaimTypes.NameIdentifier, verified.Id.ToString("D")),
            new Claim(ClaimTypes.Name, verified.Name),
            new Claim(ClaimTypes.Role, verified.CanWrite ? WorkspaceAccess.Administrator : WorkspaceAccess.ReadOnly),
            new Claim("vigiloom:principal-type", "mcp-client")
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return base.HandleChallengeAsync(properties);
    }
}
