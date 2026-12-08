extern alias ResourcesHost;

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;

namespace Vigiloom.Operations.Tests;

[TestClass]
public sealed class ResourceOpenApiTests(TestContext context)
{
    [TestMethod]
    public async Task DocumentsExternalPoliciesWithoutInternalEndpoints()
    {
        using WebApplicationFactory<ResourcesHost::Program> factory = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.ConfigureTestServices(HostWorkers.RemoveBackgroundWork);
        });
        using HttpClient client = factory.CreateClient();
        using JsonDocument? document = await client.GetFromJsonAsync<JsonDocument>("/openapi/v1.json", context.CancellationToken);
        JsonElement paths = document!.RootElement.GetProperty("paths");
        Assert.DoesNotContain(path => path.Name.StartsWith("/internal/", StringComparison.Ordinal), paths.EnumerateObject());
        JsonElement read = paths.GetProperty("/api/v1/devices").GetProperty("get");
        Assert.Contains("monitoring.read", read.GetProperty("description").GetString()!);
        Assert.IsTrue(read.GetProperty("security")[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(read.GetProperty("security")[1].TryGetProperty("ApiBearer", out _));
        Assert.IsFalse(read.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        JsonElement addressMatches = paths.GetProperty("/api/v1/devices/address-matches").GetProperty("get");
        Assert.Contains("monitoring.write", addressMatches.GetProperty("description").GetString()!);
        Assert.IsFalse(addressMatches.GetProperty("security")[0].TryGetProperty("Antiforgery", out _));
        JsonElement createOperation = paths.GetProperty("/api/v1/devices").GetProperty("post");
        Assert.Contains("monitoring.write", createOperation.GetProperty("description").GetString()!);
        Assert.IsTrue(createOperation.GetProperty("responses").TryGetProperty("429", out _));
        Assert.IsTrue(createOperation.GetProperty("responses").GetProperty("201").GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
        JsonElement create = createOperation.GetProperty("security");
        Assert.AreEqual(2, create.GetArrayLength());
        Assert.IsTrue(create[0].TryGetProperty("BrowserSession", out _));
        Assert.IsTrue(create[0].TryGetProperty("Antiforgery", out _));
        Assert.IsTrue(create[1].TryGetProperty("ApiBearer", out _));
        JsonElement recoverOperation = paths.GetProperty("/api/v1/agent/recover").GetProperty("post");
        Assert.Contains("enrollment secret", recoverOperation.GetProperty("description").GetString()!);
        JsonElement recover = recoverOperation.GetProperty("security");
        Assert.IsTrue(recover[0].TryGetProperty("AgentBearer", out _));
        JsonElement enroll = paths.GetProperty("/api/v1/agent/enroll").GetProperty("post");
        Assert.IsFalse(enroll.TryGetProperty("security", out JsonElement security) && security.GetArrayLength() > 0);
    }
}
