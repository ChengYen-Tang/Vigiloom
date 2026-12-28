using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;

namespace Vigiloom.HostMonitoring.Esxi;

internal static class Endpoints
{
    internal static void MapEsxi(this WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup("/internal/v1/esxi");
        group.MapPost("/test", async (EsxiTarget target, Collector collector, IDataProtectionProvider keys, CancellationToken token) =>
        {
            if (target.DeviceId != Guid.Empty || !TargetAddress.TryNormalize(target.Address, out string address) ||
                target.Credentials is not { Length: > 0 }) return Results.BadRequest();
            try
            {
                EsxiLogin login = EsxiCredentials.Open(keys, target);
                if (!login.IsValid()) return Results.BadRequest();
                return Results.Ok(await collector.TestAsync(address, login, token));
            }
            catch (CryptographicException) { return Results.BadRequest(); }
        });
        group.MapGet("/{id:guid}", async (Guid id, bool? machines, bool? logs, EsxiStore store, IHttpClientFactory clients,
            CancellationToken token) =>
        {
            if (!await ResourceDevices.ExistsAsync(clients, id, token)) return Results.NotFound();
            EsxiOverview? view = await store.ReadAsync(id, machines == true, logs == true, token);
            return view is null ? Results.NotFound() : Results.Ok(view);
        });
        group.MapGet("/{id:guid}/performance", async (Guid id, DateTimeOffset from, DateTimeOffset until, EsxiStore store,
            IHttpClientFactory clients, CancellationToken token) =>
        {
            if (!await ResourceDevices.ExistsAsync(clients, id, token)) return Results.NotFound();
            return Results.Ok(await store.PerformanceAsync(id, from, until, token));
        });
    }
}
