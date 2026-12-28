using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Resources.Application;

namespace Vigiloom.Resources;

internal static class InternalDeviceEndpoints
{
    public static void MapInternalDeviceManagement(this RouteGroupBuilder api)
    {
        RouteGroupBuilder devices = api.MapGroup("/device-management");
        devices.MapGet("/", async (string? search, string? sort, bool descending, bool archived, int page,
            Guid? groupId, bool? excludeSelf, DeviceManagement service, CancellationToken token) =>
            Results.Ok(await service.ListAsync(search, sort, descending, archived, page, token, groupId, excludeSelf == true)));
        devices.MapGet("/overview", async (int page, bool? excludeSelf, bool? summary, DeviceManagement service, CancellationToken token) =>
            summary == true ? Results.Ok(await service.ReadMonitoringOverviewAsync(page, token, excludeSelf: excludeSelf == true)) :
                Results.Ok(await service.ListForOverviewAsync(page, token, excludeSelf: excludeSelf == true)));
        devices.MapGet("/overview/groups/{groupId:guid}", async (Guid groupId, int page, bool? summary, DeviceManagement service, CancellationToken token) =>
            summary == true ? Results.Ok(await service.ReadMonitoringOverviewAsync(page, token, groupId)) :
                Results.Ok(await service.ListForOverviewAsync(page, token, groupId)));
        devices.MapGet("/{id:guid}", async (Guid id, DeviceManagement service, CancellationToken token) =>
            await service.GetAsync(id, token) is { } device ? Results.Ok(device) : Results.NotFound());
        devices.MapPost("/address-matches", async (AddressMatchesRequest request, DeviceManagement service, CancellationToken token) =>
            Results.Ok(await service.FindAddressMatchesAsync(request.Addresses, request.ExcludeId, token)));
        devices.MapPost("/", (DeviceWriteRequest request, DeviceManagement service, IDataProtectionProvider keys, CancellationToken token) =>
            WriteAsync(null, request, service, keys, token));
        devices.MapPut("/{id:guid}", (Guid id, DeviceWriteRequest request, DeviceManagement service, IDataProtectionProvider keys, CancellationToken token) =>
            WriteAsync(id, request, service, keys, token));
        devices.MapPost("/{id:guid}/archive", async (Guid id, DeviceArchiveRequest request, DeviceManagement service, CancellationToken token) =>
            Results.Ok(await service.SetArchivedAsync(id, request.Archive, request.Version, request.ActorId, token)));
        devices.MapDelete("/{id:guid}", async (Guid id, [Microsoft.AspNetCore.Mvc.FromBody] DeviceDeleteRequest request, DeviceDeletion service, CancellationToken token) =>
            Results.Ok(await service.DeleteAsync(id, request.Version, request.ActorId, token)));
    }

    private static async Task<IResult> WriteAsync(Guid? id, DeviceWriteRequest request, DeviceManagement service,
        IDataProtectionProvider keys, CancellationToken token)
    {
        DeviceInput input = request.Input;
        if (input.Esxi is not null) return Results.BadRequest();
        if (request.ProtectedLogin is not null)
        {
            EsxiTarget target = new(id ?? Guid.Empty, input.Address ?? "", [], request.ProtectedLogin);
            try { input = input with { Esxi = EsxiCredentials.Open(keys, target) }; }
            catch (CryptographicException) { return Results.BadRequest(); }
        }
        return Results.Ok(id.HasValue ? await service.UpdateAsync(id.Value, input, request.ActorId, token)
            : await service.CreateAsync(input, request.ActorId, token));
    }
}
