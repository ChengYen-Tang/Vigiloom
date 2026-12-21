using System.Net;
using System.Security.Claims;
using Vigiloom.Contracts.Exports;

namespace Vigiloom.Web.Exports;

internal static class ExportEndpoints
{
    public static void AddMonitoringExports(this IServiceCollection services)
    {
        services.AddScoped<MonitoringFiles>();
        services.AddHttpClient("export-grants", (provider, client) =>
        {
            string address = provider.GetRequiredService<IConfiguration>()["Services:Identity:Url"]
                ?? throw new InvalidOperationException("Identity URL is required for downloads.");
            client.BaseAddress = new Uri(address.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(5);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
          .AddServiceDiscovery();
    }

    public static void MapMonitoringExports(this WebApplication app)
    {
        app.MapPost("/api/v1/exports", (MonitoringExport selection, HttpContext context, MonitoringFiles files) =>
            Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out Guid actor) && actor != Guid.Empty
                ? Download(selection, actor, context, files) : Results.Forbid())
            .RequireAuthorization("MonitoringApiRead").RequireRateLimiting("api-client");

        // A scoped grant is the only accepted input. No caller-provided filters or cookie can expand its scope.
        app.MapPost("/api/v1/exports/download", async (ExportTicket request, HttpContext context,
            IHttpClientFactory clients, MonitoringFiles files, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (string.IsNullOrWhiteSpace(request.Ticket)) return Results.Unauthorized();
            using HttpClient client = clients.CreateClient("export-grants");
            using HttpResponseMessage response = await client.PostAsJsonAsync("internal/identity/mcp-exports/redeem", request, token);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return Results.Unauthorized();
            response.EnsureSuccessStatusCode();
            ExportGrant? grant = await response.Content.ReadFromJsonAsync<ExportGrant>(cancellationToken: token);
            return grant is null ? Results.Unauthorized() : Download(grant.Selection, grant.CredentialId, context, files);
        }).AllowAnonymous().RequireRateLimiting("api-client");
    }

    private static IResult Download(MonitoringExport selection, Guid actor, HttpContext context, MonitoringFiles files)
    {
        if (!selection.IsValid()) return Results.BadRequest();
        context.Response.Headers.CacheControl = "private, no-store, no-transform";
        bool single = selection.Files.Length <= 1;
        return Results.Stream(stream => files.WriteAsync(stream, selection, actor, context.RequestAborted),
            single ? "text/csv; charset=utf-8" : "application/zip",
            selection.EventPage is not null ? "vigiloom-events.csv" : single ? $"{selection.Files[0].Kind}-{selection.Files[0].ResourceId:D}.csv" : "vigiloom.zip");
    }
}
