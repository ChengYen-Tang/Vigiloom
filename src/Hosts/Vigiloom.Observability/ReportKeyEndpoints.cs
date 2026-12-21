using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application;

namespace Vigiloom.Observability;

internal static class ReportKeyEndpoints
{
    internal static void MapReportKeyEndpoints(this WebApplication app)
    {
        app.MapGet("/internal/v1/services/{id:guid}/report-key", async (Guid id, ServiceInstanceAdministration services, CancellationToken token) =>
            await services.GetServiceAsync(id, token) is { IsSelf: false, StoppedAt: null, ArchivedAt: null } service
                ? Results.Ok(service) : Results.NotFound());
        app.MapPost("/internal/v1/services/{id:guid}/report-key", async (Guid id, RotateReportKeyCommand command, ReportKeyAdministration administration, CancellationToken token) =>
        {
            if (id.Version != 7 || command.ActorId.Version != 7 || command.Version is not { Length: 8 }) return Results.BadRequest();
            return Results.Ok(await administration.RotateAsync(id, command.Version, command.ActorId, token));
        });
    }
}
