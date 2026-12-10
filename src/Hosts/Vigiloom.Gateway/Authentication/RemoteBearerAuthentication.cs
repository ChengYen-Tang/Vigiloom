using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Vigiloom.Gateway.Authentication;

internal abstract class RemoteBearerAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IHttpClientFactory clients) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private bool throttled;
    private string? retryAfter;
    protected abstract string ClientName { get; }
    protected abstract string IdentityPath { get; }
    protected virtual bool VerifyRejectedRequests => false;
    protected virtual HttpRequestMessage CreateRequest(AuthenticationHeaderValue? authorization) =>
        new(HttpMethod.Get, IdentityPath) { Headers = { Authorization = authorization } };
    protected virtual void ConfigureRequest(HttpRequestMessage request) { }
    protected abstract Task<Claim[]?> ReadIdentityAsync(HttpResponseMessage response, CancellationToken token);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        bool hasBearer = AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out AuthenticationHeaderValue? authorization) &&
            string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(authorization.Parameter);
        if (!hasBearer && !VerifyRejectedRequests) return AuthenticateResult.NoResult();
        using HttpRequestMessage request = CreateRequest(hasBearer ? authorization : null);
        ConfigureRequest(request);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", Request.Scheme);
        if (Context.Connection.RemoteIpAddress is { } address)
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", address.ToString());
        using HttpResponseMessage response = await clients.CreateClient(ClientName).SendAsync(request, Context.RequestAborted);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return AuthenticateResult.Fail("Invalid credential.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throttled = true;
            retryAfter = response.Headers.RetryAfter?.ToString();
            return AuthenticateResult.Fail("Identity service rate limit exceeded.");
        }
        response.EnsureSuccessStatusCode();
        if (!hasBearer) return AuthenticateResult.Fail("A bearer credential is required.");
        Claim[]? claims = await ReadIdentityAsync(response, Context.RequestAborted);
        if (claims is null) return AuthenticateResult.Fail("Invalid identity response.");
        ClaimsPrincipal principal = new(new ClaimsIdentity(claims, ClientName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, ClientName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!throttled) return base.HandleChallengeAsync(properties);
        Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (retryAfter is not null) Response.Headers.RetryAfter = retryAfter;
        return Task.CompletedTask;
    }
}
