using Vigiloom.Infrastructure.Clients.Packages;
using Microsoft.AspNetCore.Mvc;
using Vigiloom.Contracts.Agent;
using Vigiloom.Web.AgentPackages;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Api;

internal static class AgentPackageUiEndpoints
{
    public static void MapAgentPackageUiEndpoints(this WebApplication app)
    {
        app.MapGet("/settings/agent-tools/grant-sysmon-read", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            Stream script = typeof(AgentPackageUiEndpoints).Assembly.GetManifestResourceStream("Vigiloom.Agent.GrantSysmonRead.ps1")
                ?? throw new InvalidOperationException("Sysmon permission script is missing.");
            return Results.File(script, "application/octet-stream", "grant-sysmon-read.ps1");
        }).RequireAuthorization(AccessPolicies.Administrator).RequireRateLimiting("api-client");
        app.MapPost("/settings/agent-packages/download", async ([FromForm] string version, [FromForm] string runtimeIdentifier,
            HttpContext context, IAgentPackageLibrary library, ILogger<RemoteAgentPackageLibrary> logger, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async _ =>
            {
                AgentPackageNavigation location = AgentPackageNavigation.Read(context.Request.Query);
                location = location with { Releases = location.Releases ?? 1 };
                try
                {
                    bool cached = await library.CacheAsync(version, runtimeIdentifier, token);
                    return Results.Redirect(location.Url(download: cached ? "saved" : "unavailable"));
                }
                catch (InvalidOperationException error)
                {
                    logger.LogWarning(error, "Agent package conflicts with an existing version or assignment.");
                    return Results.Redirect(location.Url(download: "conflict"));
                }
                catch (Exception error) when (error is IOException or HttpRequestException)
                {
                    logger.LogWarning(error, "Could not download Agent package.");
                    return Results.Redirect(location.Url(download: "error"));
                }
            }, allowApiCredential: false)).RequireAuthorization(AccessPolicies.Administrator).RequireRateLimiting("api-client");

        app.MapPost("/settings/agent-packages/{id:guid}/remove", async (Guid id, HttpContext context, IAgentPackageLibrary library,
            ILogger<RemoteAgentPackageLibrary> logger, CancellationToken token) => await ApiMutation.ExecuteAsync(context, async _ =>
        {
            AgentPackageNavigation location = AgentPackageNavigation.Read(context.Request.Query);
            try
            {
                AgentPackageRemovalResult result = await library.RemoveAsync(id, token);
                return Results.Redirect(location.Url(remove: result switch
                {
                    AgentPackageRemovalResult.Removed => "removed",
                    AgentPackageRemovalResult.InUse => "in-use",
                    _ => "missing"
                }));
            }
            catch (IOException error)
            {
                logger.LogWarning(error, "Could not remove cached Agent package.");
                return Results.Redirect(location.Url(remove: "error"));
            }
        }, allowApiCredential: false)).RequireAuthorization(AccessPolicies.Administrator).RequireRateLimiting("api-client");
    }
}
