using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring;

internal static class HostInventoryEndpoints
{
    public static void MapHostInventoryDeliveries(this WebApplication app)
    {
        const string route = "/internal/v1/security-inventory/{deliveryId:guid}";
        app.MapGet(route, ReadAsync).Produces<HostInventoryPayload[]>().Produces(404).Produces(410);
        app.MapDelete(route, CompleteAsync).Produces(204);
    }

    private static async Task<IResult> ReadAsync(Guid deliveryId, Guid agentId, Guid deviceId, long deviceGeneration,
        IDbContextFactory<HostMonitoringDbContext> contexts, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        HostInventoryPayload[] payloads = await ForDelivery(db, deliveryId, agentId, deviceId, deviceGeneration).AsNoTracking()
            .OrderBy(batch => batch.RowId).Select(batch => new HostInventoryPayload(batch.BatchId, batch.Payload))
            .Take(HostInventoryDelivery.MaximumChunks + 1).ToArrayAsync(token);
        if (payloads.Length > HostInventoryDelivery.MaximumChunks)
            throw new InvalidOperationException("An inventory delivery exceeds the chunk limit.");
        if (payloads.Length > 0) return Results.Ok(payloads);
        return await db.Set<DeletedHostDevice>().AnyAsync(device => device.DeviceId == deviceId, token)
            ? Results.StatusCode(StatusCodes.Status410Gone) : Results.NotFound();
    }

    private static async Task<IResult> CompleteAsync(Guid deliveryId, Guid agentId, Guid deviceId, long deviceGeneration,
        IDbContextFactory<HostMonitoringDbContext> contexts, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await ForDelivery(db, deliveryId, agentId, deviceId, deviceGeneration).ExecuteDeleteAsync(token);
        return Results.NoContent();
    }

    private static IQueryable<HostSecurityBatch> ForDelivery(HostMonitoringDbContext db, Guid deliveryId, Guid agentId, Guid deviceId, long generation) =>
        db.HostSecurityBatches.Where(batch => batch.InventoryDeliveryId == deliveryId && batch.AgentId == agentId &&
            batch.DeviceId == deviceId && batch.DeviceGeneration == generation);
}
