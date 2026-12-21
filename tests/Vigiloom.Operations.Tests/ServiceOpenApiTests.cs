extern alias HostMonitoring;
extern alias NetworkHost;
extern alias ObservabilityHost;

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Vigiloom.Operations.Tests;

[TestClass]
public sealed class ServiceOpenApiTests(TestContext context)
{
    [TestMethod]
    public async Task DocumentsOnlyPublicPathsAndTheirAuthorization()
    {
        await VerifyAsync<NetworkHost::Program>("/api/v1/devices/{id}/ping", "get", "ApiBearer");
        await VerifyAsync<HostMonitoring::Program>("/api/v1/agent/heartbeat", "post", "AgentBearer");
        await VerifyAsync<Program>("/api/v1/devices/{deviceId}/host-logs", "get", "ApiBearer");
        await VerifyAsync<ObservabilityHost::Program>("/api/v1/health-reports/{targetId}", "post", "ServiceSourceBearer");
    }

    private async Task VerifyAsync<TProgram>(string path, string method, string scheme) where TProgram : class
    {
        using WebApplicationFactory<TProgram> factory = new WebApplicationFactory<TProgram>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.UseSetting("Hangfire:Enabled", "false");
            host.UseSetting("Temporal:Enabled", "false");
            host.ConfigureTestServices(services =>
            {
                foreach (ServiceDescriptor? descriptor in services.Where(item => item.ServiceType == typeof(IHostedService) &&
                    item.ImplementationType?.Namespace?.StartsWith("Vigiloom.", StringComparison.Ordinal) == true).ToArray())
                    services.Remove(descriptor);
                HostWorkers.RemoveBackgroundWork(services);
            });
        });
        using HttpClient client = factory.CreateClient();
        using JsonDocument? document = await client.GetFromJsonAsync<JsonDocument>("/openapi/v1.json", context.CancellationToken);
        JsonElement paths = document!.RootElement.GetProperty("paths");
        Assert.DoesNotContain(item => item.Name.StartsWith("/internal/", StringComparison.Ordinal), paths.EnumerateObject());
        JsonElement security = paths.GetProperty(path).GetProperty(method).GetProperty("security");
        Assert.Contains(item => item.TryGetProperty(scheme, out _), security.EnumerateArray());
        if (path.EndsWith("/host-logs", StringComparison.Ordinal))
        {
            JsonElement webhook = paths.GetProperty("/api/v1/line/webhook").GetProperty("post");
            Assert.IsTrue(webhook.GetProperty("security")[0].TryGetProperty("LineSignature", out _));
            JsonElement linePath = paths.TryGetProperty("/api/v1/admin/line/", out JsonElement line) ? line : paths.GetProperty("/api/v1/admin/line");
            JsonElement lineWrite = linePath.GetProperty("put").GetProperty("security")[0];
            Assert.IsTrue(lineWrite.TryGetProperty("BrowserSession", out _));
            Assert.IsTrue(lineWrite.TryGetProperty("Antiforgery", out _));
            Assert.AreEqual(2, security.GetArrayLength());
            Assert.Contains(item => item.TryGetProperty("BrowserSession", out _), security.EnumerateArray());
        }
        if (typeof(TProgram) == typeof(NetworkHost::Program))
        {
            JsonElement retention = paths.GetProperty("/api/v1/settings/ping/retention");
            Assert.IsTrue(retention.GetProperty("get").GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
            Assert.IsTrue(retention.GetProperty("put").GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
            Assert.IsTrue(paths.GetProperty("/api/v1/settings/ping/retention/preview").GetProperty("post").GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        }
        if (typeof(TProgram) == typeof(ObservabilityHost::Program))
        {
            foreach (string signal in new[] { "logs", "metrics", "traces" })
            {
                JsonElement export = paths.GetProperty($"/api/v1/otlp/v1/{signal}").GetProperty("post");
                Assert.IsTrue(!export.TryGetProperty("security", out JsonElement required) || required.GetArrayLength() == 0);
            }
            JsonElement observation = paths.GetProperty("/api/v1/service-discovery/observations").GetProperty("post");
            Assert.IsTrue(observation.GetProperty("security")[0].TryGetProperty("ServiceSourceBearer", out _));
            Assert.IsTrue(observation.GetProperty("responses").TryGetProperty("413", out _));
            Assert.IsTrue(observation.GetProperty("requestBody").GetProperty("content").TryGetProperty("application/json", out _));
        }
        if (scheme != "ServiceSourceBearer")
        {
            string schemaPath = scheme == "AgentBearer" ? "/api/v1/devices/{deviceId}/host-metrics" : path;
            JsonElement response = paths.GetProperty(schemaPath).GetProperty("get").GetProperty("responses").GetProperty("200");
            Assert.IsTrue(response.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
        }
        if (scheme == "AgentBearer")
        {
            JsonElement yaraAgent = paths.GetProperty("/api/v1/agent/yara-scans/next").GetProperty("get");
            Assert.IsTrue(yaraAgent.GetProperty("security")[0].TryGetProperty("AgentBearer", out _));
            Assert.IsTrue(yaraAgent.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
            JsonElement capacityStatus = paths.GetProperty("/api/v1/devices/{id}/agent-queue-capacity-status").GetProperty("get").GetProperty("security");
            Assert.Contains(item => item.TryGetProperty("ApiBearer", out _), capacityStatus.EnumerateArray());
            JsonElement capacityWrite = paths.GetProperty("/api/v1/agent-management/queue-capacity/platform").GetProperty("put");
            Assert.IsTrue(capacityWrite.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
            Assert.IsTrue(capacityWrite.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
            JsonElement metricSeriesSecurity = paths.GetProperty("/api/v1/devices/{deviceId}/host-metrics/series").GetProperty("get").GetProperty("security");
            Assert.Contains(x => x.TryGetProperty("BrowserSession", out _), metricSeriesSecurity.EnumerateArray());
            Assert.Contains(x => x.TryGetProperty("ApiBearer", out _), metricSeriesSecurity.EnumerateArray());
            JsonElement metricAdmin = paths.GetProperty("/api/v1/agent-management/metric-settings/platform").GetProperty("put");
            Assert.IsTrue(metricAdmin.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
            Assert.IsTrue(metricAdmin.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
            Assert.IsTrue(paths.GetProperty("/api/v1/agent/metric-settings").GetProperty("get").GetProperty("security")[0].TryGetProperty("AgentBearer", out _));
            Assert.IsFalse(paths.TryGetProperty("/api/v1/settings/host-metrics/retention", out _));
            JsonElement integrityStatus = paths.GetProperty("/api/v1/devices/{id}/integrity/settings-status").GetProperty("get");
            Assert.Contains(item => item.TryGetProperty("ApiBearer", out _), integrityStatus.GetProperty("security").EnumerateArray());
            Assert.IsTrue(integrityStatus.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
            JsonElement inventoryStatus = paths.GetProperty("/api/v1/devices/{id}/inventory-settings-status").GetProperty("get");
            Assert.Contains(item => item.TryGetProperty("ApiBearer", out _), inventoryStatus.GetProperty("security").EnumerateArray());
            JsonElement replayPath = paths.TryGetProperty("/api/v1/agent-management/replay-policy/", out JsonElement replay) ? replay : paths.GetProperty("/api/v1/agent-management/replay-policy");
            JsonElement replayWrite = replayPath.GetProperty("put").GetProperty("security")[0];
            Assert.IsTrue(replayWrite.TryGetProperty("BrowserSession", out _));
            Assert.IsTrue(replayWrite.TryGetProperty("Antiforgery", out _));
            JsonElement inboxPath = paths.TryGetProperty("/api/v1/settings/agent-inbox/", out JsonElement inbox) ? inbox : paths.GetProperty("/api/v1/settings/agent-inbox");
            JsonElement inboxWrite = inboxPath.GetProperty("put").GetProperty("security")[0];
            Assert.IsTrue(inboxWrite.TryGetProperty("BrowserSession", out _));
            Assert.IsTrue(inboxWrite.TryGetProperty("Antiforgery", out _));
            JsonElement thresholdWrite = paths.GetProperty("/api/v1/devices/{deviceId}/host-metric-threshold").GetProperty("put");
            Assert.AreEqual(1, thresholdWrite.GetProperty("security").GetArrayLength());
            Assert.IsTrue(thresholdWrite.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
            Assert.IsTrue(thresholdWrite.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
            Assert.IsFalse(thresholdWrite.GetProperty("security")[0].TryGetProperty("ApiBearer", out _));
            Assert.IsTrue(thresholdWrite.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
        }
    }
}
