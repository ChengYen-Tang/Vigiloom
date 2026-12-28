using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Resources.Application;

namespace Vigiloom.Resources;

internal static class DeviceEndpoints
{
    public static void MapDeviceManagement(this WebApplication app)
    {
        RouteGroupBuilder devices = app.MapGroup("/api/v1/devices").RequireRateLimiting("api-client");
        devices.ProducesProblem(StatusCodes.Status429TooManyRequests);
        devices.MapGet("/", async (string? search, string? sort, bool? descending, bool? archived, int? page, DeviceManagement service, CancellationToken token) =>
            search?.Length > 256 || page is < 1 or > 42949672 || sort is not (null or "name" or "address" or "created")
                ? Results.BadRequest() : Results.Ok(await service.ListAsync(search, sort, descending ?? false, archived ?? false, page ?? 1, token)))
            .RequireAuthorization("MonitoringApiRead").WithDescription("Requires monitoring.read for API credentials.").Produces<DevicePage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        devices.MapGet("/{id:guid}", async (Guid id, DeviceManagement service, CancellationToken token) =>
            await service.GetAsync(id, token) is { } device ? Results.Ok(device) : Results.NotFound())
            .RequireAuthorization("MonitoringApiRead").Produces<DeviceDetails>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        devices.MapGet("/address-matches", async (string address, Guid? excludeId, DeviceManagement service, CancellationToken token) =>
            address.Length > 253 ? Results.BadRequest() : Results.Ok(await service.FindAddressMatchesAsync(address, excludeId, token)))
            .RequireAuthorization("DeviceWrite").WithDescription("Requires monitoring.write for API credentials.").Produces<IReadOnlyList<DeviceDetails>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        devices.MapPost("/", async (DeviceInput input, HttpContext context, DeviceManagement service, CancellationToken token) =>
            (input.Public || input.Esxi is not null) && !context.User.IsInRole("Administrator") ? Results.Forbid() :
            await ApiMutation.ExecuteAsync(context, async actor => Response(await service.CreateAsync(input, actor, token), created: true), allowApiCredential: !input.Public))
            .RequireAuthorization("DeviceWrite").Produces<DeviceDetails>(201).ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403);
        devices.MapPut("/{id:guid}", async (Guid id, DeviceInput input, HttpContext context, DeviceManagement service, CancellationToken token) =>
            (input.Publication is not null || input.Esxi is not null) && !context.User.IsInRole("Administrator") ? Results.Forbid() :
            await ApiMutation.ExecuteAsync(context, async actor => Response(await service.UpdateAsync(id, input, actor, token)), allowApiCredential: input.Publication is null))
            .RequireAuthorization("DeviceWrite").Produces<DeviceDetails>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
        devices.MapDelete("/{id:guid}", async (Guid id, [Microsoft.AspNetCore.Mvc.FromBody] DeviceVersionRequest input, HttpContext context, DeviceDeletion service, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async actor => (await service.DeleteAsync(id, input.Version, actor, token)) switch
            {
                DeviceResultStatus.Success => Results.NoContent(),
                DeviceResultStatus.NotFound => Results.NotFound(),
                DeviceResultStatus.Conflict => Results.Conflict(),
                _ => Results.BadRequest()
            }, allowApiCredential: false))
            .RequireAuthorization("Administrator").Produces(204).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
        devices.MapPost("/{id:guid}/archive", async (Guid id, DeviceVersionRequest input, HttpContext context, DeviceManagement service, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async actor => Response(await service.SetArchivedAsync(id, true, input.Version, actor, token))))
            .RequireAuthorization("DeviceWrite").Produces<DeviceDetails>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
        devices.MapPost("/{id:guid}/restore", async (Guid id, DeviceVersionRequest input, HttpContext context, DeviceManagement service, CancellationToken token) =>
            await ApiMutation.ExecuteAsync(context, async actor => Response(await service.SetArchivedAsync(id, false, input.Version, actor, token))))
            .RequireAuthorization("DeviceWrite").Produces<DeviceDetails>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
    }

    private static IResult Response(DeviceResult result, bool created = false) => result.Status switch
    {
        DeviceResultStatus.Success when created => Results.Created($"/api/v1/devices/{result.Device!.Id:D}", result.Device),
        DeviceResultStatus.Success => Results.Ok(result.Device),
        DeviceResultStatus.Invalid => Results.ValidationProblem(result.Errors!.ToDictionary(x => x.Key, x => x.Value)),
        DeviceResultStatus.NotFound => Results.NotFound(),
        _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The device has changed or cannot be modified in its current state.",
            extensions: new Dictionary<string, object?> { ["code"] = "device_conflict" })
    };
}
