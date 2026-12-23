using Vigiloom.Infrastructure.Clients.Management;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Services;

namespace Vigiloom.Web.Api;

internal static class ServiceDiscoveryEndpoints
{
    public static void MapServiceDiscoveryEndpoints(this WebApplication app)
    {
        RouteGroupBuilder services = app.MapGroup("/api/v1/service-discovery/services").RequireAuthorization(AccessPolicies.Administrator)
            .RequireRateLimiting("api-client");
        services.MapPost("/", async (RegisterApplicationInput request, HttpContext context,
            ApplicationRegistrationClient registration, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async actor =>
            {
                if (string.IsNullOrWhiteSpace(request.ServiceKey) ||
                    string.IsNullOrWhiteSpace(request.Environment) || string.IsNullOrWhiteSpace(request.DisplayName)) return Results.BadRequest();
                try
                {
                    RegisterApplicationResult result = await registration.RegisterAsync(new(request.ServiceKey, request.Environment,
                        request.DisplayName, request.ServiceNamespace ?? "", actor), token);
                    return Results.Ok(result);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or
                    System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.ServiceUnavailable)
                { return Results.StatusCode((int)ex.StatusCode.Value); }
            }, allowApiCredential: false))
            .Produces<RegisterApplicationResult>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429);
        services.MapPost("/{serviceId:guid}/{action}", async (Guid serviceId, string action, ServiceInstanceUpdate request,
            HttpContext context, IApplicationManagement management, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async actor =>
            {
                if (serviceId.Version != 7 || action is not ("stop" or "resume" or "archive" or "restore")) return Results.BadRequest();
                ApplicationStateChangeStatus result = action is "archive" or "restore"
                    ? await management.SetArchivedAsync(serviceId, request.Version, action == "archive", actor, token)
                    : await management.SetStoppedAsync(serviceId, request.Version, action == "stop", actor, token);
                return result switch
                {
                    ApplicationStateChangeStatus.Updated => Results.NoContent(),
                    ApplicationStateChangeStatus.NotFound => Results.NotFound(),
                    _ => Results.Conflict()
                };
            }, allowApiCredential: false))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048))
            .Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(413).ProducesProblem(429);
    }
}

/// <summary>Application identity selected by an administrator.</summary>
internal sealed record RegisterApplicationInput(string ServiceKey, string Environment, string DisplayName, string? ServiceNamespace);
