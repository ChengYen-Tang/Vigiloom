using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Observability.Application;

namespace Vigiloom.Observability;

internal static class InstanceAdministrationEndpoints
{
    internal static void MapInstanceAdministration(this WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup("/internal/v1/instance-admin");
        group.MapGet("/policy", async (InstancePolicyAdministration policy, CancellationToken token) => Results.Ok(await policy.GetAsync(token)));
        group.MapPut("/policy", async (UpdateInstancePolicyCommand command, InstancePolicyAdministration policy, CancellationToken token) =>
        {
            try { return await policy.UpdateAsync(command.Input, command.ActorId, token) is { } result ? Results.Ok(result) : Results.Conflict(); }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
        group.MapGet("/services/{id:guid}", async (Guid id, ServiceInstanceAdministration instances, CancellationToken token, int page = 1) =>
            id.Version != 7 || page is < 1 or > 1000 ? Results.BadRequest() : Results.Ok(await instances.ListAsync(id, page, token)));
        group.MapGet("/services/{id:guid}/ids", async (Guid id, ServiceInstanceAdministration instances, CancellationToken token) =>
            id.Version != 7 ? Results.BadRequest() : Results.Ok(await instances.GetInstanceIdsAsync(id, token)));
        group.MapPost("/services/{id:guid}/lookup", async (Guid id, Guid[] ids, ServiceInstanceAdministration instances, CancellationToken token) =>
            id.Version != 7 ? Results.BadRequest() : Results.Ok(await instances.GetInstancesAsync(id, ids, token)));
        group.MapPost("/{id:guid}", async (Guid id, ChangeInstanceCommand command, ServiceInstanceAdministration instances, CancellationToken token) =>
            Results.Ok(await instances.SetRetiredAsync(id, command.Version, command.Retired, command.ActorId, token)));
        group.MapPost("/services/{serviceId:guid}/instances/{instanceId:guid}/delete", async (Guid serviceId, Guid instanceId,
            DeleteInstanceCommand command, ServiceInstanceAdministration instances, EventOutbox events, CancellationToken token) =>
            serviceId.Version != 7 || instanceId.Version != 7 || command.ActorId.Version != 7
                ? Results.BadRequest() : Results.Ok(await instances.DeleteAsync(serviceId, instanceId, command.Version, command.ActorId, events, token)));
    }
}
