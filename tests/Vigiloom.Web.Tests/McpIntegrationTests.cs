extern alias GatewayHost;
extern alias IdentityHost;
extern alias McpHost;
extern alias ResourcesHost;

using Hangfire;
using Hangfire.Common;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Infrastructure.Scheduling.Jobs;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Exports;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;
using ResourcesHost::Vigiloom.Resources.Persistence;

namespace Vigiloom.Web.Tests;

[TestClass, DoNotParallelize, TestCategory("Database"), TestCategory("Integration")]
public sealed class McpIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task GatewayEnforcesRevocationAndPersistsTheActualCredentialInResourceAudit() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(identityDb.ConnectionString, token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            byte[] secret = RandomNumberGenerator.GetBytes(32);
            byte[] hash = SHA256.HashData([.. "MCP:"u8, .. secret]);
            await using IdentityAccessDbContext owners = await identity.Contexts.CreateDbContextAsync(token);
            Guid issuer = await owners.Users.Where(user => user.UserName == "admin").Select(user => user.Id).SingleAsync(token);
            ApiCredential admin = new("writer", hash, true, now.AddHours(1), issuer, TokenUse.Both);
            ApiCredential reader = new("reader", hash, false, now.AddHours(1), issuer, TokenUse.Both);
            ApiCredential api = new("web", SHA256.HashData(secret), false, now.AddHours(1), issuer);
            ApiCredential expired = new("expired", hash, true, now.AddHours(-1), issuer, TokenUse.Both);
            await using (IdentityAccessDbContext db = await identity.Contexts.CreateDbContextAsync(token))
            {
                db.ApiCredentials.AddRange(admin, reader, expired, api);
                await db.SaveChangesAsync(token);
            }
            string Key(ApiCredential credential) => $"vlg_{credential.Id:D}.{WebEncoders.Base64UrlEncode(secret)}";

            DbContextOptions<ResourcesDbContext> options = new DbContextOptionsBuilder<ResourcesDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using ResourcesDbContext resourcesDb = new(options);
            await resourcesDb.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
            using WebApplicationFactory<ResourcesHost::Program> resources = Server<ResourcesHost::Program>(builder =>
            {
                builder.UseSetting("ConnectionStrings:Resources", database.ConnectionString);
                // Retain audit events in this isolated outbox. No live message broker or background dispatcher.
                builder.ConfigureTestServices(services =>
                {
                    foreach (Microsoft.Extensions.DependencyInjection.ServiceDescriptor service in services.Where(s =>
                        s.ServiceType == typeof(IHostedService) && s.ImplementationType?.Namespace?.StartsWith("Vigiloom.", StringComparison.Ordinal) == true).ToArray())
                        services.Remove(service);
                });
            });
            using HttpClient resourceClient = resources.CreateClient();
            Guid deviceId = Guid.CreateVersion7();
            Guid scanId = Guid.CreateVersion7();
            Guid serviceId = Guid.CreateVersion7();
            WebApplicationBuilder app = WebApplication.CreateBuilder();
            app.WebHost.UseUrls("http://127.0.0.1:0");
            await using WebApplication evidence = app.Build();
            evidence.MapGet($"/internal/v1/services/{serviceId:D}/traces", (int page) =>
            {
                ServiceTraceEvidence row = new(now, now, now, null, $"範例-{page}", "ok", "trace", "span", null);
                return new ServiceEvidencePage<ServiceTraceEvidence>([row], page == 1, false);
            });
            evidence.MapGet($"/internal/v1/yara-scans/devices/{deviceId:D}/{scanId:D}", () =>
                new YaraScanJob(scanId, Guid.CreateVersion7(), deviceId, admin.McpActorId!.Value, new("test", "test", 100, 5), now, null, now));
            evidence.MapPost("/internal/v1/audit/event-access", () => Results.Ok());
            await evidence.StartAsync(token);
            string source = evidence.Urls.Single();
            // Hangfire's process-wide logger may still point to a previously disposed test host.
            GlobalConfiguration.Configuration.UseNoOpLogProvider();
            await HangfireSchemaInstaller.InstallAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> web = Server<Program>(builder =>
            {
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.UseSetting("ConnectionStrings:Vigiloom", database.ConnectionString);
                builder.UseSetting("ConnectionStrings:Scheduling", database.ConnectionString);
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Observability:Url", source);
                builder.UseSetting("Services:Operations:Url", source);
            });
            using HttpClient webClient = web.CreateClient();
            using WebApplicationFactory<McpHost::Program> mcp = Server<McpHost::Program>(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Web:Url", webClient.BaseAddress!.AbsoluteUri);
                builder.UseSetting("Services:Resources:Url", resourceClient.BaseAddress!.AbsoluteUri);
                builder.UseSetting("Services:Operations:Url", source);
                builder.UseSetting("Services:Security:Url", source);
            });
            using HttpClient mcpClient = mcp.CreateClient();
            using WebApplicationFactory<GatewayHost::Program> gateway = Server<GatewayHost::Program>(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("ReverseProxy:Clusters:mcp:Destinations:mcp:Address", mcpClient.BaseAddress!.AbsoluteUri);
                builder.UseSetting("ReverseProxy:Clusters:web:Destinations:web:Address", webClient.BaseAddress!.AbsoluteUri);
            });
            using HttpClient http = gateway.CreateClient();
            Uri endpoint = new(http.BaseAddress!, "/mcp");
            async Task Reject(ApiCredential key)
            {
                using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key(key));
                using HttpResponseMessage response = await http.SendAsync(request, token);
                Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            }
            Task<McpClient> Connect(ApiCredential key) => McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Key(key) }
            }), cancellationToken: token);
            await Reject(expired);
            await Reject(api);
            using (HttpResponseMessage anonymous = await http.PostAsync(endpoint, null, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (HttpResponseMessage hidden = await http.GetAsync("/internal/v1/schedules?page=1", token))
                Assert.AreEqual(HttpStatusCode.NotFound, hidden.StatusCode);
            await using McpClient writer = await Connect(admin);
            await using McpClient viewer = await Connect(reader);
            Assert.DoesNotContain(tool => tool.Name == "delete_group", await viewer.ListToolsAsync(cancellationToken: token));
            Assert.Contains(tool => tool.Name == "delete_group", await writer.ListToolsAsync(cancellationToken: token));
            async Task<JsonElement> Call(McpClient client, string name, Dictionary<string, object?> args)
            {
                CallToolResult response = await client.CallToolAsync(name, args, cancellationToken: token);
                Assert.AreNotEqual(true, response.IsError, name + " " + response.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                return response.StructuredContent!.Value;
            }
            JsonElement created = await Call(writer, "add_monitoring_target", new() { ["create_group"] = new { input = new GroupInput("QA", "isolated") } });
            JsonElement group = created.GetProperty("group");
            Guid id = group.GetProperty("id").GetGuid();
            JsonElement found = await Call(viewer, "list_groups", new() { ["search"] = "QA", ["page"] = 1 });
            Assert.AreEqual(id, found.GetProperty("items")[0].GetProperty("id").GetGuid());
            JsonElement job = await Call(viewer, "query_yara_scans", new() { ["get_yara_scan"] = new { deviceId, scanId } });
            Assert.AreEqual(scanId, job.GetProperty("id").GetGuid());
            Assert.AreEqual(now, job.GetProperty("startedAt").GetDateTimeOffset());
            await Call(writer, "delete_group", new() { ["id"] = id, ["version"] = group.GetProperty("version").GetString() });
            Assert.AreEqual(2, await resourcesDb.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM scheduling.Outbox WHERE Payload LIKE {"%" + admin.McpActorId!.Value + "%"} AND Payload LIKE {"%" + id + "%"}
                """).SingleAsync(token));

            IRecurringJobManager schedules = web.Services.GetRequiredService<IRecurringJobManager>();
            const string trigger = "vigiloom-mcp-test";
            schedules.AddOrUpdate(trigger, Job.FromExpression<INetworkAutomaticSpeedJob>(job => job.RunAsync(CancellationToken.None), "isolated"),
                Cron.Never(), new RecurringJobOptions());
            JsonElement scheduleList = await Call(writer, "read_schedules", new() { ["list_schedules"] = new { } });
            Assert.AreEqual(trigger, scheduleList.GetProperty("items")[0].GetProperty("id").GetString());
            JsonElement scheduled = await Call(writer, "run_schedule", new() { ["trigger_schedule"] = new { scheduleId = trigger } });
            string runId = scheduled.GetProperty("jobId").GetString()!;
            JsonElement run = await Call(writer, "read_schedules", new() { ["get_scheduled_run"] = new { jobId = runId } });
            Assert.AreEqual("Enqueued", run.GetProperty("state").GetString());
            Assert.IsTrue((await Call(writer, "delete_scheduled_run", new() { ["jobId"] = runId })).GetProperty("accepted").GetBoolean());
            Assert.IsTrue((await Call(writer, "run_schedule", new() { ["requeue_scheduled_run"] = new { jobId = runId } })).GetProperty("accepted").GetBoolean());
            await Call(writer, "remove_schedule", new() { ["scheduleId"] = trigger });
            Assert.AreEqual(4, await resourcesDb.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM scheduling.DashboardAudit WHERE ActorId = {admin.McpActorId!.Value} AND Result = 'accepted'
                """).SingleAsync(token));

            ExportSelection file = new(ExportKind.Traces, serviceId, now.AddHours(-1), now);
            using (HttpRequestMessage webExport = new(HttpMethod.Post, "/api/v1/exports") { Content = JsonContent.Create(new MonitoringExport([file])) })
            {
                webExport.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key(reader));
                using HttpResponseMessage webCsv = await http.SendAsync(webExport, token);
                Assert.AreEqual(HttpStatusCode.OK, webCsv.StatusCode);
                Assert.Contains("範例-2", await webCsv.Content.ReadAsStringAsync(token));
            }
            JsonElement export = await Call(viewer, "export_monitoring_data", new() { ["files"] = new[] { file } });
            string path = export.GetProperty("path").GetString()!;
            Assert.AreEqual("/api/v1/exports/download", path);
            using HttpResponseMessage csv = await http.PostAsJsonAsync(path, export.GetProperty("body"), token);
            Assert.AreEqual(HttpStatusCode.OK, csv.StatusCode);
            byte[] data = await csv.Content.ReadAsByteArrayAsync(token);
            Assert.IsTrue(data.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            string[] rows = Encoding.UTF8.GetString(data).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.HasCount(3, rows);
            Assert.Contains("範例-2", rows[2]);
            await using (IdentityAccessDbContext db = await identity.Contexts.CreateDbContextAsync(token))
            {
                (await db.ApiCredentials.SingleAsync(c => c.Id == reader.Id, token)).Revoke(DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(token);
            }
            await Reject(reader);
            using HttpResponseMessage denied = await http.PostAsJsonAsync(path, export.GetProperty("body"), token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        }, outerToken), context.CancellationToken);

    private static WebApplicationFactory<T> Server<T>(Action<IWebHostBuilder> settings) where T : class
    {
        WebApplicationFactory<T> server = new WebApplicationFactory<T>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Vigiloom:SelfTelemetry:Enabled", "false");
            settings(builder);
        });
        server.UseKestrel(0);
        return server;
    }
}
