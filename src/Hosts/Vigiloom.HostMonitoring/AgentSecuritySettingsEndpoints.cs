using System.Net.Http.Json;
using System.Net;
using Microsoft.Net.Http.Headers;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Baseline;

namespace Vigiloom.HostMonitoring;

internal static class AgentSecuritySettingsEndpoints
{
    public static void MapAgentSecuritySettingsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/agent/inventory/status", async (int? contract, HttpContext context, IHttpClientFactory clients, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (contract is not (null or 5)) return Results.BadRequest();
            RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
            using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync("internal/v1/agent-inventory-status", identity, token);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            response.EnsureSuccessStatusCode();
            InventorySourceStatus[]? status = await response.Content.ReadFromJsonAsync<InventorySourceStatus[]>(cancellationToken: token)
                ?? throw new InvalidOperationException("Security service returned empty inventory status.");
            if (contract == 5)
            {
                context.Response.Headers["Vigiloom-Inventory-Contract"] = "5";
                string schemas = "4, 5, 7, 8, 9, 10";
                if (response.Headers.Contains("Vigiloom-Rpm-Updates")) schemas += ", 14";
                if (response.Headers.Contains("Vigiloom-Process-Usage")) schemas += ", 16";
                context.Response.Headers["Vigiloom-Inventory-Schemas"] = schemas;
                bool supportsUpdate = context.Request.Headers.TryGetValue("Vigiloom-Windows-Update-Contract", out Microsoft.Extensions.Primitives.StringValues requested) && requested.Count == 1 && requested[0] == "9";
                if (supportsUpdate) context.Response.Headers["Vigiloom-Windows-Update-Contract"] = "9";
                else
                {
                    if (status.Any(x => x.Source == InventorySource.WindowsUpdate && x.ActiveGeneration is not null)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    status = status.Where(x => x.Source != InventorySource.WindowsUpdate).ToArray();
                }
            }
            else
            {
                if (status.Any(x => x.Source > InventorySource.HostVolumes && x.ActiveGeneration is not null)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                status = status.Where(x => x.Source <= InventorySource.HostVolumes).ToArray();
            }
            return Results.Ok(status);
        }).Produces<InventorySourceStatus[]>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429).ProducesProblem(503)
          .WithSummary("Inspect this Agent's inventory source progress");
        app.MapGet("/api/v1/agent/integrity-status/{scopeId:guid}", async (Guid scopeId, HttpContext context, IHttpClientFactory clients, CancellationToken token) =>
        {
            if (scopeId.Version != 7) return Results.BadRequest();
            RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
            using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync($"internal/v1/agent-integrity-status/{scopeId:D}", identity, token);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            response.EnsureSuccessStatusCode();
            IntegrityScopeStatus status = await response.Content.ReadFromJsonAsync<IntegrityScopeStatus>(cancellationToken: token)
                ?? throw new InvalidOperationException("Security service returned empty integrity status.");
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(status);
        }).Produces<IntegrityScopeStatus>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429).ProducesProblem(503);
        app.MapGet("/api/v1/agent/baseline-settings", async (HttpContext context, IHttpClientFactory clients, CancellationToken token) =>
        {
            RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
            BaselineSettingsSnapshot snapshot = await clients.CreateClient("security").GetFromJsonAsync<BaselineSettingsSnapshot>(
                $"internal/v1/agent-settings/{identity.DeviceId:D}/baseline", token)
                ?? throw new InvalidOperationException("Security service returned empty baseline settings.");
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(snapshot);
        }).Produces<BaselineSettingsSnapshot>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(429);
        app.MapGet("/api/v1/agent/inventory-settings", async (int? contract, HttpContext context, IHttpClientFactory clients, CancellationToken token) =>
        {
            if (contract is not (null or 2)) return Results.BadRequest();
            RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
            InventorySettingsSnapshot? snapshot = await clients.CreateClient("security").GetFromJsonAsync<InventorySettingsSnapshot>(
                $"internal/v1/agent-settings/{identity.DeviceId:D}/inventory", token)
                ?? throw new InvalidOperationException("Security service returned empty inventory settings.");
            if (contract is null && snapshot.Settings.CollectCommandLine)
                snapshot = InventorySettingsSnapshot.Create(new(snapshot.Settings.ScanIntervalSeconds));
            return Reply(context, snapshot.Revision, snapshot);
        }).Produces<InventorySettingsSnapshot>().Produces(304).ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429);
        app.MapGet("/api/v1/agent/integrity-settings", async (HttpContext context, IHttpClientFactory clients, CancellationToken token) =>
        {
            RegisteredAgentIdentity identity = (RegisteredAgentIdentity)context.Items[typeof(RegisteredAgentIdentity)]!;
            IntegritySettingsSnapshot snapshot = await clients.CreateClient("security").GetFromJsonAsync<IntegritySettingsSnapshot>(
                $"internal/v1/agent-settings/{identity.DeviceId:D}/integrity", token)
                ?? throw new InvalidOperationException("Security service returned empty integrity settings.");
            return Reply(context, snapshot.Revision, snapshot);
        }).Produces<IntegritySettingsSnapshot>().Produces(304).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429);
    }

    private static IResult Reply<T>(HttpContext context, string revision, T snapshot)
    {
        EntityTagHeaderValue tag = new($"\"{revision}\"");
        context.Response.GetTypedHeaders().ETag = tag;
        context.Response.Headers.CacheControl = "private, no-store";
        return context.Request.GetTypedHeaders().IfNoneMatch?.Any(x => x.Equals(EntityTagHeaderValue.Any) || x.Compare(tag, useStrongComparison: false)) == true
            ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(snapshot);
    }
}
