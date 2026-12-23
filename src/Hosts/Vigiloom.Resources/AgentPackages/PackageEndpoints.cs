using Vigiloom.Resources.Application.AgentPackages;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Resources.AgentPackages;

internal static class PackageEndpoints
{
    internal static void MapInternalPackages(this RouteGroupBuilder api)
    {
        api.MapGet("/agent-packages", async (int? page, PackageCatalog catalog, CancellationToken token) =>
            page is < 1 or > 20000 ? Results.BadRequest() : Results.Ok(await catalog.ListAsync(page ?? 1, token)));
        api.MapPost("/agent-packages/fleet", async (FleetQuery query, AgentAssignments assignments, CancellationToken token) =>
            query.Offset < 0 ? Results.BadRequest() : Results.Ok(await assignments.ReadFleetAsync(query, token)));
        api.MapPost("/agent-packages/assign", async (FleetCommand request, AgentAssignments assignments, CancellationToken token) =>
            request.Changes is not { Length: > 0 } ? Results.BadRequest() : Results.Ok(await assignments.AssignFleetAsync(request, token)));
        api.MapPost("/agent-packages/versions", async (string[] versions, PackageCatalog catalog, CancellationToken token) =>
            Results.Ok(await catalog.GetVersionsAsync(versions, token)));
        api.MapPost("/agent-packages/download-progress", (DownloadPackage request, PackageCatalog catalog,
            AgentInstallerStore installers, ILogger<PackageCatalog> logger, CancellationToken token) =>
            Results.Stream(async output =>
            {
                async Task Report(string phase, int percent)
                {
                    await System.Text.Json.JsonSerializer.SerializeAsync(output, new { phase, percent }, cancellationToken: token);
                    await output.WriteAsync("\n"u8.ToArray(), token);
                    await output.FlushAsync(token);
                }

                await Report("starting", 0);
                try
                {
                    bool saved = await catalog.DownloadAsync(request.Version, request.RuntimeIdentifier, token,
                        (installer, percent) => Report(installer ? "installer" : "package", percent));
                    await Report(!saved ? "failed" : installers.IsCached(request.Version, request.RuntimeIdentifier)
                        ? "done" : "packageOnly", 100);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning(error, "Agent package download failed.");
                    await Report("failed", 0);
                }
            }, "application/x-ndjson"));
        api.MapPost("/agent-packages/download", async (DownloadPackage request, PackageCatalog catalog, CancellationToken token) =>
        {
            try { return await catalog.DownloadAsync(request.Version, request.RuntimeIdentifier, token) ? Results.NoContent() : Results.NotFound(); }
            catch (InvalidOperationException) { return Results.Conflict(); }
        });
        api.MapDelete("/agent-packages/{id:guid}/cache", async (Guid id, PackageCatalog catalog, CancellationToken token) =>
            Results.Ok(await catalog.RemoveAsync(id, token)));
        api.MapGet("/agents/{id:guid}/assignment", async (Guid id, AgentAssignments assignments, CancellationToken token) =>
            await assignments.GetAsync(id, token) is { } result ? Results.Ok(result) : Results.NotFound());
        api.MapGet("/agents/{id:guid}/target", async (Guid id, AgentAssignments assignments, CancellationToken token) =>
            await assignments.GetTargetAsync(id, token) is { } target ? Results.Ok(target) : Results.NoContent());
        api.MapGet("/agents/{id:guid}/update-targets/{updateId:guid}", async (Guid id, Guid updateId, AgentAssignments assignments, CancellationToken token) =>
            await assignments.GetRecordedTargetAsync(id, updateId, token) is { } target ? Results.Ok(target) : Results.NotFound());
        api.MapPut("/agents/{id:guid}/assignment", async (Guid id, AgentVersionAssignmentCommand request, AgentAssignments assignments, CancellationToken token) =>
            Results.Ok(await assignments.SetAsync(id, request, token)));
        api.MapGet("/agents/{id:guid}/update/targets/{name}", async (Guid id, string name, AgentPackageAccess access, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            byte[]? content = await access.ReadManifestAsync(id, name, token);
            return content is null ? Results.NotFound() : Results.File(content, "application/json");
        });
        api.MapGet("/agents/{id:guid}/update/packages/{name}", async (Guid id, string name, AgentPackageAccess access, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            Stream? stream = await access.OpenArchiveAsync(id, name, token);
            return stream is null ? Results.NotFound() : Results.Stream(stream, "application/octet-stream");
        });
    }

    internal sealed record DownloadPackage(string Version, string RuntimeIdentifier);
}
