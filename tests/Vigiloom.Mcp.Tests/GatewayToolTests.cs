extern alias GatewayHost;

using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Resources;

[assembly: Parallelize(Scope = ExecutionScope.ClassLevel)]

namespace Vigiloom.Mcp.Tests;

[TestClass]
public sealed class GatewayToolTests(TestContext context)
{
    [TestMethod]
    public async Task GatewayRequiresPurposeBoundCredentialsAndAppliesToolPermissions()
    {
        CancellationToken token = context.CancellationToken;
        Guid readerId = Guid.CreateVersion7();
        Guid adminId = Guid.CreateVersion7();
        string readerKey = $"vlg_{readerId:D}.{new string('a', 43)}";
        string adminKey = $"vlg_{adminId:D}.{new string('b', 43)}";
        bool revoked = false;
        List<GroupWriteRequest> writes = [];
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication upstream = builder.Build();
        MonitoringQueries monitoring = new();
        monitoring.Map(upstream);
        VirtualizationQueries virtualization = new();
        virtualization.Map(upstream);
        DashboardQueries dashboard = new();
        dashboard.Map(upstream);
        upstream.MapPost("/internal/identity/mcp-credentials/validate", (VerifyApiCredentialRequest request) =>
            request.Value == adminKey && !revoked ? Results.Ok(new VerifiedApiCredentialResponse(adminId, "administrator", true))
            : request.Value == readerKey ? Results.Ok(new VerifiedApiCredentialResponse(readerId, "reader", false)) : Results.Unauthorized());
        upstream.MapGet("/internal/v1/group-management/", (HttpRequest request, int page, string? search) =>
            request.Headers.ContainsKey("Authorization") || request.Headers.ContainsKey("Cookie") || search != "A & B"
                ? Results.BadRequest() : Results.Ok(new GroupPage([], page, 20, 0)));
        upstream.MapPost("/internal/v1/group-management/", (GroupWriteRequest request) =>
        {
            writes.Add(request);
            return Results.Ok(new GroupResult(GroupResultStatus.Success));
        });
        Guid sourceId = Guid.CreateVersion7();
        upstream.MapPost($"/internal/v1/intelligence/sources/{sourceId:D}/offline-import", async (HttpRequest request, Guid actorId) =>
        {
            Assert.AreEqual(adminId, actorId);
            Assert.IsNull(request.Headers.Authorization.FirstOrDefault());
            using StreamReader reader = new(request.Body);
            Assert.AreEqual("offline data", await reader.ReadToEndAsync(request.HttpContext.RequestAborted));
            return Results.Ok(0);
        });
        upstream.MapGet("/internal/v1/agent-installers/1.2.3/win-x64", (HttpRequest request) =>
            request.Headers.ContainsKey("Authorization") ? Results.BadRequest() : Results.File("installer"u8.ToArray(), "application/octet-stream", "installer.zip"));
        await upstream.StartAsync(token);
        string address = upstream.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using WebApplicationFactory<Program> mcp = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseUrls("http://127.0.0.1:0");
            web.UseSetting("Vigiloom:SelfTelemetry:Enabled", "false");
            web.UseSetting("Services:Identity:Url", address);
            web.UseSetting("Services:Resources:Url", address);
            web.UseSetting("Services:Security:Url", address);
            web.UseSetting("Services:HostMonitoring:Url", address);
            web.UseSetting("Services:Observability:Url", address);
            web.UseSetting("Services:Operations:Url", address);
            web.UseSetting("Services:Network:Url", address);
        });
        mcp.UseKestrel(0);
        using HttpClient backend = mcp.CreateClient();
        using WebApplicationFactory<GatewayHost::Program> gateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(web =>
        {
            web.UseUrls("http://127.0.0.1:0");
            web.UseSetting("Vigiloom:SelfTelemetry:Enabled", "false");
            web.UseSetting("ReverseProxy:Clusters:mcp:Destinations:mcp:Address", backend.BaseAddress!.AbsoluteUri);
        });
        gateway.UseKestrel(0);
        using HttpClient http = gateway.CreateClient();
        Uri endpoint = new(http.BaseAddress!, "/mcp");
        async Task AssertRejected(string? key)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
            if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using HttpResponseMessage response = await http.SendAsync(request, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        await AssertRejected(null);
        await AssertRejected("vlm_" + adminKey[4..]);
        await AssertRejected("vlg_" + new string('0', 80));
        Task<McpClient> Connect(string key) => McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + key }
        }), cancellationToken: token);
        await using McpClient reader = await Connect(readerKey);
        string guidance = await ReadGuidesAsync(reader, token);
        IList<McpClientTool> visible = await reader.ListToolsAsync(cancellationToken: token);
        Assert.Contains(tool => tool.Name == "list_groups", visible);
        Assert.DoesNotContain(tool => tool.Name == "add_monitoring_target", visible);
        CallToolResult found = await reader.CallToolAsync("list_groups",
            new Dictionary<string, object?> { ["search"] = "A & B", ["page"] = 2 }, cancellationToken: token);
        Assert.AreEqual(2, found.StructuredContent!.Value.GetProperty("page").GetInt32());
        await monitoring.VerifyAsync(reader, token);
        await virtualization.VerifyAsync(reader, token);
        await dashboard.VerifyAsync(reader, token);
        Dictionary<string, object?> input = new() { ["create_group"] = new { input = new GroupInput("QA", "Test") } };
        McpProtocolException forbidden = await Assert.ThrowsExactlyAsync<McpProtocolException>(
            () => reader.CallToolAsync("add_monitoring_target", input, cancellationToken: token).AsTask());
        Assert.Contains("Access forbidden", forbidden.Message);
        Assert.IsEmpty(writes);
        await using McpClient administrator = await Connect(adminKey);
        IList<McpClientTool> all = await administrator.ListToolsAsync(cancellationToken: token);
        Assert.Contains(tool => tool.Name == "add_monitoring_target", all);
        MethodInfo[] tools = typeof(Program).Assembly.GetTypes().SelectMany(type => type.GetMethods())
            .Where(method => method.IsDefined(typeof(McpServerToolAttribute))).ToArray();
        await using AsyncServiceScope scope = mcp.Services.CreateAsyncScope();
        foreach (Type type in tools.Select(method => method.DeclaringType!).Distinct())
            _ = ActivatorUtilities.CreateInstance(scope.ServiceProvider, type);
        string ToolName(MethodInfo method) => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(method.Name);
        static IEnumerable<string> Operations(McpClientTool tool) =>
            tool.JsonSchema.TryGetProperty("maxProperties", out JsonElement max) && max.GetInt32() == 1
                ? tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name)
                : [tool.Name];
        Assert.IsLessThan(tools.Length / 2, all.Count);
        Assert.AreSequenceEqual(tools.Select(ToolName).Order(StringComparer.Ordinal), all.SelectMany(Operations).Order(StringComparer.Ordinal));
        string[] map = await File.ReadAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "mcp-coverage.md"), token);
        string[][] roleRows = map.SkipWhile(row => !row.StartsWith("| Family / API |", StringComparison.Ordinal))
            .Skip(2).TakeWhile(row => row.StartsWith('|')).Select(row => row.Split('|')).ToArray();
        foreach (McpClientTool tool in all)
        foreach (string operation in Operations(tool))
        {
            string name = tool.Name == operation ? operation : $"{tool.Name}.{operation}";
            Assert.IsTrue(guidance.Contains($"`{name}`", StringComparison.Ordinal), $"Missing guidance for {name}");
            int column = visible.Any(item => item.Name == tool.Name) ? 2 : 3;
            Assert.Contains(row => row[column].Contains($"`{tool.Name}`", StringComparison.Ordinal)
                && row[column].Contains($"`{operation}`", StringComparison.Ordinal), roleRows, $"Check the role and API map for {name}");
        }
        Assert.AreSequenceEqual(tools.Where(method => !method.IsDefined(typeof(AuthorizeAttribute))).Select(ToolName).Order(StringComparer.Ordinal),
            visible.SelectMany(Operations).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(tool => tool.ProtocolTool.Annotations?.ReadOnlyHint != true, visible);
        Assert.Contains(tool => tool.Name == "delete_device" && tool.ProtocolTool.Annotations?.DestructiveHint == true, all);
        foreach (string excluded in new[] { "account", "credential", "token", "role", "user" })
            Assert.DoesNotContain(name => name.Contains(excluded, StringComparison.Ordinal), all.SelectMany(Operations));
        await Assert.ThrowsExactlyAsync<McpProtocolException>(
            () => administrator.CallToolAsync("create_api_credential", cancellationToken: token).AsTask());
        CallToolResult wrongGroup = await reader.CallToolAsync("query_groups", input, cancellationToken: token);
        Assert.IsTrue(wrongGroup.IsError);
        Dictionary<string, object?> ambiguous = new(input) { ["create_device"] = new { } };
        CallToolResult rejected = await administrator.CallToolAsync("add_monitoring_target", ambiguous, cancellationToken: token);
        Assert.IsTrue(rejected.IsError);
        Assert.IsEmpty(writes);
        CallToolResult created = await administrator.CallToolAsync("add_monitoring_target", input, cancellationToken: token);
        Assert.AreNotEqual(true, created.IsError);
        Assert.AreEqual(adminId, Assert.ContainsSingle(writes).ActorId);
        CallToolResult installer = await administrator.CallToolAsync("read_agent_releases",
            new Dictionary<string, object?> { ["get_agent_installer"] = new { version = "1.2.3", runtimeIdentifier = "win-x64" } }, cancellationToken: token);
        string bundle = installer.StructuredContent!.Value.GetProperty("path").GetString()!;
        CallToolResult upload = await administrator.CallToolAsync("prepare_kev_import",
            new Dictionary<string, object?> { ["sourceId"] = sourceId }, cancellationToken: token);
        string path = upload.StructuredContent!.Value.GetProperty("path").GetString()!;
        foreach (string? key in new[] { null, readerKey, adminKey })
        {
            HttpStatusCode expected = key is null ? HttpStatusCode.Unauthorized : key == readerKey ? HttpStatusCode.Forbidden : HttpStatusCode.OK;
            using HttpRequestMessage get = new(HttpMethod.Get, bundle);
            using HttpRequestMessage post = new(HttpMethod.Post, path) { Content = new ByteArrayContent("offline data"u8.ToArray()) };
            if (key is not null) post.Headers.Authorization = get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using HttpResponseMessage download = await http.SendAsync(get, token);
            Assert.AreEqual(expected, download.StatusCode);
            if (key == adminKey) Assert.AreEqual("installer", await download.Content.ReadAsStringAsync(token));
            using HttpResponseMessage imported = await http.SendAsync(post, token);
            Assert.AreEqual(expected, imported.StatusCode);
        }
        revoked = true;
        await AssertRejected(adminKey);
        using HttpRequestMessage read = new(HttpMethod.Post, endpoint)
        {
            Content = System.Net.Http.Json.JsonContent.Create(new
            {
                jsonrpc = "2.0", id = 1, method = "resources/read", @params = new { uri = "vigiloom://guides/host" }
            })
        };
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
        using HttpResponseMessage denied = await http.SendAsync(read, token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    private static async Task<string> ReadGuidesAsync(McpClient client, CancellationToken token)
    {
        Assert.IsNotNull(client.ServerInstructions);
        IList<McpClientResource> resources = await client.ListResourcesAsync(cancellationToken: token);
        Assert.Contains(resource => resource.Uri == "vigiloom://guides/diagnostics", resources);
        Assert.Contains(resource => resource.Uri == "vigiloom://guides/issues", resources);
        List<string> guides = [];
        foreach (McpClientResource resource in resources)
        {
            Assert.AreEqual($"vigiloom://guides/{resource.Name}", resource.Uri);
            Assert.AreEqual("text/markdown", resource.MimeType);
            Assert.Contains(resource.Uri, client.ServerInstructions);
            ReadResourceResult result = await client.ReadResourceAsync(resource.Uri, cancellationToken: token);
            TextResourceContents content = Assert.IsInstanceOfType<TextResourceContents>(Assert.ContainsSingle(result.Contents));
            Assert.AreEqual(resource.Uri, content.Uri);
            Assert.AreEqual(resource.MimeType, content.MimeType);
            Assert.StartsWith("# ", content.Text);
            if (resource.Name == "diagnostics")
            {
                Assert.Contains("`get_workspace`", content.Text);
                Assert.Contains("vigiloom://guides/issues", content.Text);
            }
            if (resource.Name == "issues")
            {
                Assert.Contains("https://github.com/ChengYen-Tang/Vigiloom/issues", content.Text);
                Assert.Contains("vigiloom://guides/diagnostics", content.Text);
                Assert.Contains("explicit approval", content.Text);
            }
            guides.Add(content.Text);
        }
        await Assert.ThrowsExactlyAsync<McpProtocolException>(() =>
            client.ReadResourceAsync("vigiloom://guides/unknown", cancellationToken: token).AsTask());
        return string.Join("\n", guides);
    }
}
