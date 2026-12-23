using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Vigiloom.Contracts.Exports;
using Vigiloom.Identity.Application;

namespace Vigiloom.Identity;

internal static class ExportEndpoints
{
    public static void MapExportGrants(this WebApplication app)
    {
        ITimeLimitedDataProtector protector = app.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Vigiloom.Mcp.MonitoringExport.v1").ToTimeLimitedDataProtector();
        RouteGroupBuilder route = app.MapGroup("/internal/identity/mcp-exports");
        route.MapPost("/issue", async (ExportGrant grant, ApiCredentialVerifier verifier, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (grant.Selection?.IsValid() != true) return Results.BadRequest();
            if (!await verifier.IsMcpActorActiveAsync(grant.CredentialId, token)) return Results.Unauthorized();
            DateTimeOffset expires = DateTimeOffset.UtcNow.AddMinutes(5);
            string ticket = protector.Protect(JsonSerializer.Serialize(grant), expires);
            return Results.Ok(new ExportDownload("/api/v1/exports/download", "POST", new(ticket), expires,
                grant.Selection.Files.Length <= 1 ? "text/csv" : "application/zip"));
        });
        route.MapPost("/redeem", async (ExportTicket request, ApiCredentialVerifier verifier, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (string.IsNullOrEmpty(request.Ticket)) return Results.Unauthorized();
            ExportGrant? grant;
            try { grant = JsonSerializer.Deserialize<ExportGrant>(protector.Unprotect(request.Ticket)); }
            catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
            {
                return Results.Unauthorized();
            }
            return grant is not null && await verifier.IsMcpActorActiveAsync(grant.CredentialId, token)
                ? Results.Ok(grant) : Results.Unauthorized();
        });
    }
}
