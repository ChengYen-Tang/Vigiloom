using Microsoft.AspNetCore.Mvc;
using ModelContextProtocol;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Clients.Security;
using Vigiloom.Mcp.Tools;

namespace Vigiloom.Mcp;

internal static class FileTransfers
{
    public static void MapFileTransfers(this WebApplication app)
    {
        RouteGroupBuilder files = app.MapGroup("/mcp/files")
            .RequireAuthorization(policy => policy.RequireRole(WorkspaceAccess.Administrator));
        files.MapPost("/kev/{sourceId:guid}", async (Guid sourceId, HttpRequest request,
            IntelligenceImportAccess importer, IHttpContextAccessor http, CancellationToken token) =>
        {
            if (sourceId.Version != 7 || request.ContentLength is <= 0 or > 67108864) return Results.BadRequest();
            return Results.Ok(await importer.ImportAsync(sourceId, request.Body, http.ActorId(), token));
        }).WithMetadata(new RequestSizeLimitAttribute(67108864));

        files.MapGet("/agent-installers/{version}/{rid}", async (string version, string rid,
            IHttpClientFactory clients, HttpContext context, CancellationToken token) =>
        {
            string path;
            try { path = FileTools.InstallerPath(version, rid); }
            catch (McpException) { return Results.BadRequest(); }
            using HttpClient client = clients.CreateClient("installers");
            using HttpResponseMessage response = await client.GetAsync("internal/v1/" + path, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode) return Results.StatusCode((int)response.StatusCode);
            context.Response.ContentLength = response.Content.Headers.ContentLength;
            context.Response.ContentType = "application/octet-stream";
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.ContentDisposition = response.Content.Headers.ContentDisposition?.ToString();
            await response.Content.CopyToAsync(context.Response.Body, token);
            return Results.Empty;
        });
    }
}
