using Microsoft.AspNetCore.Mvc;
using Vigiloom.Contracts.Agent;
using Vigiloom.Resources.Application.AgentIdentity;
using System.Net.Http.Json;
using System.Security.Claims;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Resources.AgentPackages;

internal static class AgentEnrollmentEndpoints
{
    internal static void MapAgentEnrollment(this WebApplication app)
    {
        RouteGroupBuilder agent = app.MapGroup("/api/v1/agent").RequireRateLimiting("api-client");
        agent.MapPost("/install", async (AgentInstallationRequest request, HttpContext context, IHttpClientFactory clients,
            AgentRegistration registrations, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (string.IsNullOrWhiteSpace(request.UserName) || string.IsNullOrEmpty(request.Password)) return Results.Unauthorized();
            HttpClient client = clients.CreateClient("agent-installation-identity");
            using HttpResponseMessage login = await client.PostAsJsonAsync("internal/identity/password-login", new PasswordLoginRequest(request.UserName, request.Password), token);
            if (!login.IsSuccessStatusCode) return Results.Unauthorized();
            PasswordLoginResponse? identity = await login.Content.ReadFromJsonAsync<PasswordLoginResponse>(cancellationToken: token);
            if (identity is null) return Results.Unauthorized();
            IdentityClaim[]? claims = identity.Claims;
            if (identity.RequiresTwoFactor)
            {
                if (string.IsNullOrWhiteSpace(request.TwoFactorCode)) return Results.Problem(statusCode: 401, title: "Two-factor code required", type: "two-factor-required");
                using HttpResponseMessage completion = await client.PostAsJsonAsync("internal/identity/two-factor/complete",
                    new CompleteTwoFactorRequest(identity.AccountId, identity.SecurityStamp, request.TwoFactorCode, false), token);
                if (!completion.IsSuccessStatusCode) return Results.Unauthorized();
                claims = (await completion.Content.ReadFromJsonAsync<ValidatedCookieResponse>(cancellationToken: token))?.Claims ?? [];
            }
            if (!claims.Any(claim => claim.Type == ClaimTypes.Role && claim.Value == WorkspaceAccess.Administrator)) return Results.Forbid();
            AgentInstallationResponse? installation = await registrations.InstallAsync(request.Name, request.Address, identity.AccountId, request.InstallationId, request.EnrollmentSecret, token);
            return installation is not null ? Results.Ok(installation) : Results.BadRequest();
        }).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(4096));
        agent.MapPost("/enroll", async (EnrollmentRequest request, HttpContext context, AgentRegistration registrations, CancellationToken token) =>
        {
            AgentEnrollmentResult? result = await registrations.RedeemAsync(request.EnrollmentSecret, request.MachineVerifier, token);
            return result.Status == AgentRegistrationStatus.Success ? Results.Ok(new EnrollmentResponse(result.AgentId!.Value)) : Results.Unauthorized();
        }).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(2048));
        agent.MapPost("/recover", async (EnrollmentRecoveryRequest request, HttpContext context, AgentRegistration registrations, CancellationToken token) =>
        {
            AgentEnrollmentResult? result = await registrations.RecoverAsync(request.EnrollmentSecret, Bearer(context), token);
            return result.Status == AgentRegistrationStatus.Success ? Results.Ok(new EnrollmentResponse(result.AgentId!.Value)) : Results.Unauthorized();
        }).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(2048));
        agent.MapPost("/rotation/start", async (RotationRequest request, HttpContext context, AgentRegistration registrations, CancellationToken token) =>
            (await registrations.BeginRotationAsync(Bearer(context), request.MachineVerifier, token)) switch
            {
                AgentRegistrationStatus.Success => Results.NoContent(),
                AgentRegistrationStatus.Conflict => Results.Conflict(),
                _ => Results.Unauthorized()
            }).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(1024));
        agent.MapPost("/rotation/finish", async (HttpContext context, AgentRegistration registrations, CancellationToken token) =>
            await registrations.FinishRotationAsync(Bearer(context), token) == AgentRegistrationStatus.Success ? Results.NoContent() : Results.Unauthorized())
            .AllowAnonymous();
    }

    private static string? Bearer(HttpContext context)
    {
        string header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : null;
    }

}
