extern alias ObservabilityHost;
extern alias ResourcesHost;
extern alias OperationsHost;
extern alias GatewayHost;
extern alias IdentityHost;
using Vigiloom.Infrastructure.Clients.Management;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Temporalio.Client;
using Temporalio.Exceptions;
using Google.Protobuf;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using Metric = OpenTelemetry.Proto.Metrics.V1.Metric;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using OperationsHost::Vigiloom.Operations.Persistence;
using OperationsHost::Vigiloom.Operations.Application;
using OperationsHost::Vigiloom.Operations.Application.Timeline;
using OperationsHost::Vigiloom.Operations.Domain;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Contracts.Identity;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ResourcesHost::Vigiloom.Resources.Domain;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using ObservabilityHost::Vigiloom.Observability.Application;
using ObservabilityHost::Vigiloom.Observability;
using ObservabilityHost::Vigiloom.Observability.Application.Health;
using ObservabilityHost::Vigiloom.Observability.Application.Telemetry.Rollups;
using ObservabilityHost::Vigiloom.Observability.Domain.Health;
using ObservabilityHost::Vigiloom.Observability.Persistence;
using MonitoredService = ObservabilityHost::Vigiloom.Observability.Domain.MonitoredService;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Tests.Fixtures;
using AngleSharp.Html.Parser;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SelfTelemetryIntegrationTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task AcceptsSelfAndApprovedApplicationTelemetryAfterProjection(bool stability)
    {
        string? garnet = stability ? Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET") : null;
        if (stability && string.IsNullOrWhiteSpace(garnet)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET for the stability path.");
        return SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourcesDb, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (observabilityDb, middle) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, token) =>
        {
            string taskQueue = "vigiloom-req48-test-" + Guid.CreateVersion7().ToString("N");
            using WebApplicationFactory<ResourcesHost::Program> resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Production");
                web.UseUrls("http://127.0.0.1:0");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Resources"] = resourcesDb.ConnectionString, ["Services:Observability:Url"] = "http://127.0.0.1:1", ["Work:ObservabilityQueue"] = taskQueue, ["Work:AuditQueue"] = taskQueue + "-audit" }));
                web.ConfigureTestServices(services =>
                {
                    RemoveWorkers(services);
                    services.RemoveAll<IDbContextFactory<ResourcesDbContext>>();
                    services.RemoveAll<DbContextOptions<ResourcesDbContext>>();
                    services.AddPooledDbContextFactory<ResourcesDbContext>(options => options.UseSqlServer(resourcesDb.ConnectionString,
                        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")));
                    services.RemoveAll<IOutboxHandler>();
                    services.AddScoped<IOutboxHandler, NoopOutboxHandler>();
                });
            });
            resources.UseKestrel(0);
            using HttpClient resourcesClient = resources.CreateClient();
            IDbContextFactory<ResourcesDbContext> resourceContexts = resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IDbContextFactory<ResourceDeploymentLinksDbContext> deploymentContexts = resources.Services.GetRequiredService<IDbContextFactory<ResourceDeploymentLinksDbContext>>();
            await using (ResourceDeploymentLinksDbContext db = await deploymentContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> scheduleOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(resourcesDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduleOptions)) await db.Database.MigrateAsync(token);
            string resourceAddress = resources.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

            using WebApplicationFactory<OperationsHost::Program> operations = new WebApplicationFactory<OperationsHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Production");
                web.UseUrls("http://127.0.0.1:0");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Temporal:EnableOperationsWorker", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
                web.ConfigureTestServices(services => RemoveWorkers(services));
            });
            operations.UseKestrel(0);
            using HttpClient operationsClient = operations.CreateClient();
            IDbContextFactory<OperationsDbContext> operationContexts = operations.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            IDbContextFactory<CentralLogsDbContext> logContexts = operations.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>();
            IDbContextFactory<LogAdmissionDbContext> quotaContexts = operations.Services.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>();
            await using (OperationsDbContext db = await operationContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (CentralLogsDbContext db = await logContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (LogAdmissionDbContext db = await quotaContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            string operationsAddress = operations.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

            using WebApplicationFactory<ObservabilityHost::Program> observation = new WebApplicationFactory<ObservabilityHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseEnvironment("Production");
                web.UseUrls("http://127.0.0.1:0");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Observability"] = observabilityDb.ConnectionString, ["ConnectionStrings:Garnet"] = garnet,
                    ["Services:Resources:Url"] = resourceAddress, ["Services:Operations:Url"] = operationsAddress, ["Work:OperationsQueue"] = taskQueue + "-operations", ["Work:AuditQueue"] = taskQueue + "-operations", ["Vigiloom:Gateway:TrustedProxies:0"] = "127.0.0.1" }));
                web.ConfigureTestServices(services =>
                {
                    RemoveWorkers(services);
                    services.RemoveAll<IApiCredentialValidation>();
                    services.AddSingleton<IApiCredentialValidation, TestApiCredential>();
                    services.RemoveAll<IDbContextFactory<ServiceObservabilityDbContext>>();
                    services.RemoveAll<DbContextOptions<ServiceObservabilityDbContext>>();
                    services.AddPooledDbContextFactory<ServiceObservabilityDbContext>(options => options.UseSqlServer(observabilityDb.ConnectionString,
                        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")));
                });
            });
            observation.UseKestrel(0);
            using HttpClient client = observation.CreateClient();
            IDbContextFactory<ServiceObservabilityDbContext> observationContexts = observation.Services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>();
            await using (ServiceObservabilityDbContext db = await observationContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IDbContextFactory<LogAdmissionDbContext> traceQuotaContexts = observation.Services.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>();
            await using (LogAdmissionDbContext db = await traceQuotaContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> observationSchedule = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(observabilityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(observationSchedule)) await db.Database.MigrateAsync(token);
            string observationAddress = observation.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            resources.Services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] = observationAddress;
            using WebApplicationFactory<GatewayHost::Program> gateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Production");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Vigiloom:Gateway:SourceIdentityAddress"] = observationAddress,
                    ["ReverseProxy:Clusters:observability:Destinations:observability:Address"] = observationAddress.TrimEnd('/') + "/"
                }));
                web.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IApiCredentialValidation>();
                    services.AddSingleton<IApiCredentialValidation, TestApiCredential>();
                });
            });
            using HttpClient gatewayClient = gateway.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using (HttpResponseMessage blocked = await gatewayClient.GetAsync("/internal/v1/self-otlp/v1/metrics", token)) Assert.AreEqual(HttpStatusCode.NotFound, blocked.StatusCode);


            using (HttpResponseMessage initial = await PostMetricsAsync(client, token)) Assert.AreEqual(HttpStatusCode.OK, initial.StatusCode);
            Guid serviceId;
            Guid selfGroupId;
            await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token))
            {
                ApplicationService service = await db.ApplicationServices.SingleAsync(token);
                serviceId = service.Id;
                Group group = await db.Groups.SingleAsync(x => x.Name == "Self", token);
                selfGroupId = group.Id;
                Assert.IsTrue(await db.ServiceGroups.AnyAsync(x => x.ServiceId == service.Id && x.GroupId == group.Id, token));
            }
            await ProjectAsync(serviceId);
            if (stability)
            {
                using HttpResponseMessage posted = await PostMetricsAsync(client, token, useLoadMetric: true);
                Assert.AreEqual(HttpStatusCode.OK, posted.StatusCode);
                Assert.IsNull(ExportMetricsServiceResponse.Parser.ParseFrom(await posted.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
                ServiceHttpMetrics? self = await client.GetFromJsonAsync<ServiceHttpMetrics>($"/internal/v1/services/{serviceId:D}/http-metrics", token);
                Assert.IsNotNull(self);
                Assert.AreEqual(512d, self.PeakMemoryBytes);
                Assert.IsNull(self.RequestCount);
                ExportLogsServiceRequest logBatch = new()
                {
                    ResourceLogs = { new ResourceLogs { Resource = SelfResource(),
                        ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { Body = new() { StringValue = "normal" } } } } } } }
                };
                using ByteArrayContent content = new(logBatch.ToByteArray());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                using HttpResponseMessage logResponse = await client.PostAsync("/internal/v1/self-otlp/v1/logs", content, token);
                Assert.AreEqual(HttpStatusCode.OK, logResponse.StatusCode);
                Assert.IsNull(ExportLogsServiceResponse.Parser.ParseFrom(await logResponse.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
                await using (CentralLogsDbContext stored = await logContexts.CreateDbContextAsync(token))
                    Assert.AreEqual(0, await stored.LogRecords.CountAsync(token));
                Vigiloom.Contracts.Services.ServiceDetails? detail = await client.GetFromJsonAsync<Vigiloom.Contracts.Services.ServiceDetails>($"/internal/v1/services/{serviceId:D}/", token);
                Assert.IsNotNull(detail?.LastLogReceivedAt);

                using HttpResponseMessage added = await resourcesClient.PostAsJsonAsync("/internal/v1/application-services",
                    new RegisterApplicationRequest(null, "External.App", "Production", "External.App", "", Guid.CreateVersion7()), token);
                added.EnsureSuccessStatusCode();
                RegisterApplicationResult? application = await added.Content.ReadFromJsonAsync<RegisterApplicationResult>(cancellationToken: token);
                Assert.IsNotNull(application);
                await ProjectAsync(application.ServiceId);
                using HttpResponseMessage repeat = await resourcesClient.PostAsJsonAsync("/internal/v1/application-services",
                    new RegisterApplicationRequest(null, "External.App", "Production", "External.App", "", Guid.CreateVersion7()), token);
                repeat.EnsureSuccessStatusCode();
                Assert.AreEqual(new RegisterApplicationResult(application.ServiceId, false),
                    await repeat.Content.ReadFromJsonAsync<RegisterApplicationResult>(cancellationToken: token));
                using HttpResponseMessage report = await PostExternalMetricsAsync(gatewayClient, token, useLoadMetric: true);
                Assert.AreEqual(HttpStatusCode.OK, report.StatusCode);
                Assert.IsNull(ExportMetricsServiceResponse.Parser.ParseFrom(await report.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
                ServiceHttpMetrics? external = await client.GetFromJsonAsync<ServiceHttpMetrics>(
                    $"/internal/v1/services/{application.ServiceId:D}/http-metrics", token);
                Assert.IsNotNull(external);
                Assert.AreEqual(1024d, external.PeakMemoryBytes);
                Assert.IsNull(external.RequestCount);
                using HttpResponseMessage incident = await gatewayClient.GetAsync(
                    $"/api/v1/service-details/{application.ServiceId:D}/incident-evidence", token);
                Assert.AreEqual(HttpStatusCode.Unauthorized, incident.StatusCode);
                await using ServiceObservabilityDbContext database = await observationContexts.CreateDbContextAsync(token);
                Assert.AreEqual(0, await database.MetricPoints.CountAsync(token));
                return;
            }
            Guid secondId = Guid.Empty;
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, identityToken) =>
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (webDb, webToken) =>
            {
                using IdentityTestService identity = await IdentityTestService.StartAsync(identityDb.ConnectionString, webToken);
                using WebApplicationFactory<Program> webFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:Scheduling"] = webDb.ConnectionString,
                        ["Hangfire:Enabled"] = "false",
                        ["Services:Identity:Url"] = identity.Address,
                        ["Services:Operations:Url"] = operationsAddress,
                        ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                        ["Services:Network:Url"] = "http://127.0.0.1:1",
                        ["Services:Security:Url"] = "http://127.0.0.1:1",
                        ["Services:Resources:Url"] = resourceAddress,
                        ["Services:Observability:Url"] = observationAddress
                    })));
                using HttpClient webClient = PingTestSite.Client(webFactory);
                await PingTestSite.LoginAsync(webClient, "reader", webToken);
                using HttpResponseMessage response = await webClient.GetAsync($"/services?group={selfGroupId:D}", webToken);
                response.EnsureSuccessStatusCode();
                AngleSharp.Html.Dom.IHtmlDocument? page = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(webToken), webToken);
                Assert.Contains("Self", page.Body!.TextContent);
                Assert.Contains("Vigiloom.Web", page.Body.TextContent);
                AngleSharp.Dom.IElement? serviceLink = page.QuerySelector($"tbody tr a[href='/services/{serviceId:D}?group={selfGroupId:D}']");
                Assert.IsNotNull(serviceLink);
                AngleSharp.Dom.IElement? row = serviceLink.Closest("tr");
                Assert.IsNotNull(row);
                string status = row.QuerySelector(".resource-status")?.TextContent.Trim() ?? "";
                Assert.IsFalse(string.IsNullOrWhiteSpace(status));
                Assert.AreNotEqual("無法讀取", status);

                await using AsyncServiceScope scope = observation.Services.CreateAsyncScope();
                SourceCreated issued = await scope.ServiceProvider.GetRequiredService<SourceAdministration>()
                    .CreateAsync("Rotation test", Guid.CreateVersion7(), webToken);
                string rotation = $"/settings/report-key?source={issued.SourceId:D}";
                using HttpResponseMessage denied = await webClient.GetAsync(rotation, webToken);
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                using HttpClient admin = PingTestSite.Client(webFactory);
                await PingTestSite.LoginAsync(admin, "admin", webToken);
                const string addUrl = "/services?add=true";
                AngleSharp.Html.Dom.IHtmlDocument add = await new HtmlParser().ParseDocumentAsync(await admin.GetStringAsync(addUrl, webToken), webToken);
                AngleSharp.Dom.IElement? addForm = add.QuerySelector("input[name='Input.Key']")?.Closest("form");
                Assert.IsNotNull(addForm);
                Assert.IsNotNull(addForm.QuerySelector("select[name='Input.Source']:not([required]) option[value='']"));
                Dictionary<string, string> applicationFields = addForm.QuerySelectorAll("input[type=hidden][name]")
                    .ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
                applicationFields["Input.Source"] = "";
                applicationFields["Input.Name"] = "Second service";
                applicationFields["Input.Key"] = "Second.App";
                applicationFields["Input.Environment"] = "Production";
                using HttpResponseMessage added = await admin.PostAsync(addUrl, new FormUrlEncodedContent(applicationFields), webToken);
                Assert.AreEqual(HttpStatusCode.Redirect, added.StatusCode);
                secondId = Guid.Parse(added.Headers.Location!.OriginalString.Split('/')[^1]);
                string pendingPage = await admin.GetStringAsync($"/services/{secondId:D}", webToken);
                Assert.Contains("Second service", pendingPage);
                Assert.Contains("role=\"status\"", pendingPage);
                await ProjectAsync(secondId);
                string sourcesPage = await admin.GetStringAsync($"/services/{secondId:D}?sources=true", webToken);
                Assert.Contains("relink=true", sourcesPage);
                Assert.Contains("<dd>Second service</dd>", sourcesPage);
                using HttpResponseMessage confirmation = await admin.GetAsync(rotation, webToken);
                confirmation.EnsureSuccessStatusCode();
                AngleSharp.Html.Dom.IHtmlDocument prompt = await new HtmlParser().ParseDocumentAsync(await confirmation.Content.ReadAsStringAsync(webToken), webToken);
                AngleSharp.Dom.IElement? form = prompt.QuerySelector("input[name='version']")?.Closest("form");
                Assert.IsNotNull(form);
                Dictionary<string, string> fields = form.QuerySelectorAll("input[type=hidden][name]")
                    .ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
                fields["password"] = "wrong";
                using HttpResponseMessage rejected = await admin.PostAsync(rotation, new FormUrlEncodedContent(fields), webToken);
                Assert.Contains("role=\"alert\"", await rejected.Content.ReadAsStringAsync(webToken));
                fields["password"] = "Strong-Password-123";
                using HttpResponseMessage rotated = await admin.PostAsync(rotation, new FormUrlEncodedContent(fields), webToken);
                rotated.EnsureSuccessStatusCode();
                Assert.IsTrue(rotated.Headers.CacheControl?.NoStore);
                AngleSharp.Html.Dom.IHtmlDocument success = await new HtmlParser().ParseDocumentAsync(await rotated.Content.ReadAsStringAsync(webToken), webToken);
                Assert.IsNull(success.QuerySelector("dialog .overlay, dialog ul.list"));
                Assert.AreEqual("/settings/collector", success.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
                string? next = success.QuerySelector("textarea[readonly]")?.TextContent;
                Assert.IsFalse(string.IsNullOrWhiteSpace(next));
                SourceCredentials reports = scope.ServiceProvider.GetRequiredService<SourceCredentials>();
                Assert.AreEqual(issued.SourceId, (await reports.AuthenticateVersionedAsync(next, webToken))?.SourceId);
                using HttpResponseMessage replay = await admin.PostAsync(rotation, new FormUrlEncodedContent(fields), webToken);
                replay.EnsureSuccessStatusCode();
                Assert.Contains("role=\"alert\"", await replay.Content.ReadAsStringAsync(webToken));
            }, identityToken), token);
            Device device = new("Test host", "host.example", true, DateTimeOffset.UtcNow);
            await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token))
            { db.Devices.Add(device); await db.SaveChangesAsync(token); }
            Guid instanceId = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using (ServiceObservabilityDbContext db = await observationContexts.CreateDbContextAsync(token))
            {
                Guid sourceId = await db.Services.Where(x => x.Id == serviceId).Select(x => x.SourceId).SingleAsync(token);
                await db.Database.ExecuteSqlAsync($"INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES ({instanceId},{serviceId},{sourceId},{"node"},{now},{now})", token);
            }
            CreateDeploymentLinkCommand createLink = new(new(device.Id, instanceId, "Verified deployment"), Guid.CreateVersion7());
            using (HttpResponseMessage created = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments", createLink, token))
            {
                created.EnsureSuccessStatusCode();
                DeploymentLinkMutationResult? result = await created.Content.ReadFromJsonAsync<DeploymentLinkMutationResult>(cancellationToken: token);
                Assert.AreEqual(DeploymentLinkMutationStatus.Saved, result!.Status);
                DeploymentLinkPage? page = await resourcesClient.GetFromJsonAsync<DeploymentLinkPage>($"/internal/v1/application-services/{serviceId:D}/deployments", token);
                DeploymentLinkView link = Assert.ContainsSingle(page!.Items);
                Assert.AreEqual(result.Id, link.Id);
                Assert.AreEqual("Test host", link.DeviceName);
                Assert.AreEqual("node", link.InstanceName);
                using (HttpResponseMessage duplicate = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments", createLink, token))
                    Assert.AreEqual(DeploymentLinkMutationStatus.Conflict, (await duplicate.Content.ReadFromJsonAsync<DeploymentLinkMutationResult>(cancellationToken: token))!.Status);
                using HttpResponseMessage end = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments/{link.Id:D}/end", new EndDeploymentLinkCommand(new(link.Version), createLink.ActorId), token);
                end.EnsureSuccessStatusCode();
                Assert.AreEqual(DeploymentLinkMutationStatus.Saved, await end.Content.ReadFromJsonAsync<DeploymentLinkMutationStatus>(cancellationToken: token));
                using (HttpResponseMessage stale = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments/{link.Id:D}/end", new EndDeploymentLinkCommand(new(link.Version), createLink.ActorId), token))
                    Assert.AreEqual(DeploymentLinkMutationStatus.Conflict, await stale.Content.ReadFromJsonAsync<DeploymentLinkMutationStatus>(cancellationToken: token));
                DeploymentLinkPage? empty = await resourcesClient.GetFromJsonAsync<DeploymentLinkPage>($"/internal/v1/application-services/{serviceId:D}/deployments", token);
                Assert.IsEmpty(empty!.Items);
            }
            using (HttpClient remoteHttp = new()
            { BaseAddress = new Uri(resourceAddress) })
            {
                RemoteDeploymentLinks remote = new(remoteHttp);
                DeploymentLinkResult created = await remote.CreateAsync(serviceId, createLink.Input, createLink.ActorId, token);
                Assert.AreEqual(DeploymentLinkStatus.Saved, created.Status);
                DeploymentLinkPage? page = await remote.ListAsync(serviceId, 1, token);
                DeploymentLinkView link = Assert.ContainsSingle(page!.Items);
                Assert.AreEqual(created.Id, link.Id);
                Assert.AreEqual(DeploymentLinkStatus.Saved, await remote.EndAsync(serviceId, link.Id, new(link.Version), createLink.ActorId, token));
            }
            using (HttpResponseMessage accepted = await PostMetricsAsync(client, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                ExportMetricsServiceResponse body = ExportMetricsServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token));
                Assert.IsNull(body.PartialSuccess);
            }
            ulong nanos = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
            Resource resource = SelfResource();
            Span span = new()
            { Name = "self.test.span", TraceId = ByteString.CopyFrom(Enumerable.Repeat((byte)1, 16).ToArray()),
                SpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)2, 8).ToArray()), StartTimeUnixNano = nanos, EndTimeUnixNano = nanos };
            ExportTraceServiceRequest traceRequest = new()
            { ResourceSpans = { new ResourceSpans { Resource = resource,
                ScopeSpans = { new ScopeSpans { Spans = { span } } } } } };
            for (int i = 1; i < 33; i++)
            {
                Span? extra = span.Clone();
                extra.SpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)(i + 2), 8).ToArray());
                if (i < 3) extra.Status = new Status { Code = Status.Types.StatusCode.Error };
                traceRequest.ResourceSpans[0].ScopeSpans[0].Spans.Add(extra);
            }
            using (ByteArrayContent traceBody = new(traceRequest.ToByteArray()))
            {
                traceBody.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                using HttpResponseMessage trace = await client.PostAsync("/internal/v1/self-otlp/v1/traces", traceBody, token);
                Assert.AreEqual(HttpStatusCode.OK, trace.StatusCode);
                Assert.IsNull(ExportTraceServiceResponse.Parser.ParseFrom(await trace.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            ExportLogsServiceRequest logRequest = new()
            { ResourceLogs = { new ResourceLogs { Resource = resource,
                ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { TimeUnixNano = nanos, Body = new AnyValue { StringValue = "self test" } } } } } } } };
            using (ByteArrayContent logBody = new(logRequest.ToByteArray()))
            {
                logBody.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                using HttpResponseMessage log = await client.PostAsync("/internal/v1/self-otlp/v1/logs", logBody, token);
                Assert.AreEqual(HttpStatusCode.OK, log.StatusCode);
                Assert.IsNull(ExportLogsServiceResponse.Parser.ParseFrom(await log.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            await using (CentralLogsDbContext logs = await logContexts.CreateDbContextAsync(token)) Assert.AreEqual(1, await logs.LogRecords.CountAsync(token));
            await using ServiceObservabilityDbContext verify = await observationContexts.CreateDbContextAsync(token);
            Assert.AreEqual(1, await verify.MetricPoints.CountAsync(token));
            Assert.AreEqual(33, await verify.TraceSpans.CountAsync(token));
            SourceCreated externalSource;
            string reportKey;
            await using (AsyncServiceScope scope = observation.Services.CreateAsyncScope())
            {
                SourceAdministration administration = scope.ServiceProvider.GetRequiredService<SourceAdministration>();
                Guid actor = Guid.CreateVersion7();
                externalSource = await administration.CreateAsync("External", actor, token);
                ServiceSourceSummary source = (await administration.ListAsync(1, token)).Single(x => x.Id == externalSource.SourceId);
                reportKey = (await administration.RotateAsync(source.Id, Convert.FromBase64String(source.Version), actor, token)).Credential!;
            }
            ServiceObservation discovered = new("gateway-discovery", "test", "Gateway discovery");
            using (HttpResponseMessage denied = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            gatewayClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reportKey);
            using (HttpResponseMessage accepted = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered, token))
                Assert.AreEqual(HttpStatusCode.NoContent, accepted.StatusCode);
            using (HttpResponseMessage namespacedDiscovery = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered with { ServiceNamespace = "payments" }, token))
                Assert.AreEqual(HttpStatusCode.NoContent, namespacedDiscovery.StatusCode);
            using (HttpResponseMessage invalidNamespace = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered with { ServiceNamespace = new string('x', 129) }, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidNamespace.StatusCode);
            await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token))
                Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(x => x.SourceId == externalSource.SourceId && x.ServiceKey == "gateway-discovery", token));
            gatewayClient.DefaultRequestHeaders.Authorization = null;
            using (HttpResponseMessage spoofed = await PostExternalMetricsAsync(gatewayClient, token, "Vigiloom.Web"))
            {
                Assert.AreEqual(HttpStatusCode.OK, spoofed.StatusCode);
                Assert.AreEqual(1L, ExportMetricsServiceResponse.Parser.ParseFrom(await spoofed.Content.ReadAsByteArrayAsync(token)).PartialSuccess.RejectedDataPoints);
            }
            using (HttpResponseMessage pending = await PostExternalMetricsAsync(gatewayClient, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, pending.StatusCode);
                Assert.AreEqual(1L, ExportMetricsServiceResponse.Parser.ParseFrom(await pending.Content.ReadAsByteArrayAsync(token)).PartialSuccess.RejectedDataPoints);
            }
            using (HttpResponseMessage namespaced = await PostExternalMetricsAsync(gatewayClient, token, serviceNamespace: "payments"))
            {
                Assert.AreEqual(HttpStatusCode.OK, namespaced.StatusCode);
                Assert.AreEqual(1L, ExportMetricsServiceResponse.Parser.ParseFrom(await namespaced.Content.ReadAsByteArrayAsync(token)).PartialSuccess.RejectedDataPoints);
            }
            await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token))
                Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(x => x.SourceId == externalSource.SourceId, token));
            Assert.AreEqual(1, await verify.MetricPoints.CountAsync(token));
            using HttpResponseMessage registerResponse = await resourcesClient.PostAsJsonAsync("/internal/v1/application-services",
                new RegisterApplicationRequest(externalSource.SourceId, "External.App", "Production", "External.App", "", Guid.CreateVersion7()), token);
            registerResponse.EnsureSuccessStatusCode();
            RegisterApplicationResult? registration = await registerResponse.Content.ReadFromJsonAsync<RegisterApplicationResult>(cancellationToken: token);
            Assert.IsNotNull(registration);
            Assert.IsTrue(registration.Created);
            await ProjectAsync(registration.ServiceId);
            using (HttpResponseMessage configured = await client.PostAsJsonAsync("/internal/v1/health-admin/targets",
                new CreateHealthTargetCommand(new(registration.ServiceId, null,
                    new("", 30, 5, 1, 1, true, "", HealthCollectionMode.Push)), Guid.CreateVersion7()), token))
            {
                configured.EnsureSuccessStatusCode();
                HealthTargetResult? target = await configured.Content.ReadFromJsonAsync<HealthTargetResult>(cancellationToken: token);
                Assert.AreEqual(HealthTargetStatus.Saved, target!.Status);
                PushHealthReport report = new(Guid.CreateVersion7(), DateTimeOffset.UtcNow, HealthCheckObservationKind.Healthy);
                using (HttpResponseMessage denied = await gatewayClient.PostAsJsonAsync($"/api/v1/health-reports/{target.Target!.Id:D}", report, token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                gatewayClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reportKey);
                using HttpResponseMessage pushed = await gatewayClient.PostAsJsonAsync($"/api/v1/health-reports/{target.Target!.Id:D}", report, token);
                Assert.AreEqual(HttpStatusCode.NoContent, pushed.StatusCode);
                using HttpResponseMessage repeated = await gatewayClient.PostAsJsonAsync($"/api/v1/health-reports/{target.Target.Id:D}", report, token);
                Assert.AreEqual(HttpStatusCode.NoContent, repeated.StatusCode);
                gatewayClient.DefaultRequestHeaders.Authorization = null;
                ServiceHealthStatus? status = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{registration.ServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Healthy, status!.State);
            }
            using (HttpResponseMessage accepted = await PostExternalMetricsAsync(gatewayClient, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                Assert.IsNull(ExportMetricsServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            Assert.AreEqual(2, await verify.MetricPoints.CountAsync(token));
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            await using (ServiceObservabilityDbContext db = await observationContexts.CreateDbContextAsync(token))
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[Services] SET [ApprovedAt] = {start.AddMinutes(-1)} WHERE [Id] = {registration.ServiceId}", token);
            ulong timestamp = (ulong)start.AddSeconds(10).ToUnixTimeMilliseconds() * 1_000_000;
            Metric gauge = new() { Name = "load", Gauge = new Gauge { DataPoints = { new NumberDataPoint { TimeUnixNano = timestamp, AsDouble = 3.5 } } } };
            ExportMetricsServiceRequest payload = new()
            { ResourceMetrics = { new ResourceMetrics { Resource = ExternalResource(), SchemaUrl = "resource-v1",
                ScopeMetrics = { new ScopeMetrics { Scope = new InstrumentationScope { Name = "meter" }, SchemaUrl = "scope-v1", Metrics = { gauge } } } } } };
            using (HttpResponseMessage ingested = await PostExternalPayloadAsync(gatewayClient, "metrics", payload.ToByteArray(), token))
                Assert.AreEqual(HttpStatusCode.OK, ingested.StatusCode);
            Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(observationContexts).MaterializeAsync(registration.ServiceId, start, token));
            using (HttpClient reader = observation.CreateClient())
            {
                reader.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
                reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
                string prefix = $"/api/v1/service-telemetry/{registration.ServiceId:D}/metrics/windows";
                string from = Uri.EscapeDataString(start.ToString("O"));
                string until = Uri.EscapeDataString(start.AddMinutes(5).ToString("O"));
                MetricRollupWindowPage? windows = await reader.GetFromJsonAsync<MetricRollupWindowPage>($"{prefix}?from={from}&to={until}", token);
                MetricRollupWindowResponse window = Assert.ContainsSingle(windows!.Items);
                string query = $"start={from}&version={Uri.EscapeDataString(window.VersionToken)}";
                using HttpResponseMessage response = await reader.GetAsync($"{prefix}/payload?{query}", token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                ResourceMetrics decoded = ResourceMetrics.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(token));
                Assert.AreEqual("resource-v1", decoded.SchemaUrl);
                ScopeMetrics decodedScope = Assert.ContainsSingle(decoded.ScopeMetrics);
                Assert.AreEqual("scope-v1", decodedScope.SchemaUrl);
                Assert.AreEqual("meter", decodedScope.Scope.Name);
                NumberDataPoint point = Assert.ContainsSingle(Assert.ContainsSingle(decodedScope.Metrics).Gauge.DataPoints);
                Assert.AreEqual(timestamp, point.TimeUnixNano);
                Assert.AreEqual(3.5, point.AsDouble);
            }
            ulong externalNanos = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
            ExportTraceServiceRequest? externalTrace = traceRequest.Clone();
            externalTrace.ResourceSpans[0].Resource = ExternalResource();
            foreach (Span? externalSpan in externalTrace.ResourceSpans[0].ScopeSpans[0].Spans)
            {
                externalSpan.StartTimeUnixNano = externalNanos;
                externalSpan.EndTimeUnixNano = externalNanos;
            }
            using (HttpResponseMessage accepted = await PostExternalPayloadAsync(gatewayClient, "traces", externalTrace.ToByteArray(), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                Assert.IsNull(ExportTraceServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            ExportLogsServiceRequest? externalLog = logRequest.Clone();
            externalLog.ResourceLogs[0].Resource = ExternalResource();
            externalLog.ResourceLogs[0].ScopeLogs[0].LogRecords[0].TimeUnixNano = externalNanos;
            ResourceLogs secondLog = externalLog.ResourceLogs[0].Clone();
            secondLog.Resource = ExternalResource("Second.App");
            externalLog.ResourceLogs.Add(secondLog);
            using (HttpResponseMessage accepted = await PostExternalPayloadAsync(gatewayClient, "logs", externalLog.ToByteArray(), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                Assert.IsNull(ExportLogsServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            Assert.AreEqual(66, await verify.TraceSpans.CountAsync(token));
            await using (CentralLogsDbContext logs = await logContexts.CreateDbContextAsync(token))
            {
                Assert.AreEqual(3, await logs.LogRecords.CountAsync(token));
                Assert.AreEqual(1, await logs.LogRecords.CountAsync(x => x.ServiceId == secondId, token));
            }
            IConfiguration? observationConfig = observation.Services.GetRequiredService<IConfiguration>();
            observationConfig["Services:Operations:Url"] = "http://127.0.0.1:1";
            try
            {
                using HttpResponseMessage unavailable = await PostExternalPayloadAsync(gatewayClient, "logs", externalLog.ToByteArray(), token);
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            }
            finally { observationConfig["Services:Operations:Url"] = operationsAddress; }
            await using (CentralLogsDbContext logs = await logContexts.CreateDbContextAsync(token))
            {
                Assert.AreEqual(3, await logs.LogRecords.CountAsync(token));
                Assert.AreEqual(1, await logs.LogRecords.CountAsync(x => x.ServiceId == secondId, token));
            }
            foreach (string? action in new[] { "archive", "restore", "resume" })
            {
                ManagedServiceSummary? current = await resourcesClient.GetFromJsonAsync<ManagedServiceSummary>($"/internal/v1/application-services/{registration.ServiceId:D}", token);
                Assert.IsNotNull(current);
                using HttpResponseMessage changed = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{registration.ServiceId:D}/state",
                    new ApplicationStateChange(current.Version, action, Guid.CreateVersion7()), token);
                changed.EnsureSuccessStatusCode();
                Assert.AreEqual(ApplicationStateChangeStatus.Updated, await changed.Content.ReadFromJsonAsync<ApplicationStateChangeStatus>(cancellationToken: token));
                await ProjectAsync(registration.ServiceId, nameof(ApplicationStateChanged));
                await using (ServiceObservabilityDbContext db = await observationContexts.CreateDbContextAsync(token))
                {
                    MonitoredService row = await db.Services.AsNoTracking().SingleAsync(x => x.Id == registration.ServiceId, token);
                    Assert.AreEqual(action == "archive", row.ArchivedAt is not null);
                    Assert.AreEqual(action != "resume", row.RevokedAt is not null);
                }
                using HttpResponseMessage reception = await PostExternalMetricsAsync(gatewayClient, token);
                Assert.AreEqual(HttpStatusCode.OK, reception.StatusCode);
                ExportMetricsServiceResponse result = ExportMetricsServiceResponse.Parser.ParseFrom(await reception.Content.ReadAsByteArrayAsync(token));
                if (action == "resume") Assert.IsNull(result.PartialSuccess);
                else Assert.AreEqual(1L, result.PartialSuccess.RejectedDataPoints);
            }
            await using (AsyncServiceScope scope = observation.Services.CreateAsyncScope())
            {
                SourceAdministration administration = scope.ServiceProvider.GetRequiredService<SourceAdministration>();
                SourceCreated replacement = await administration.CreateAsync("Replacement", Guid.CreateVersion7(), token);
                IReadOnlyList<ServiceSourceSummary> choices = await administration.ListAsync(1, token);
                Assert.IsTrue(choices.Single(item => item.Id == externalSource.SourceId).InUse);
                Assert.IsFalse(choices.Single(item => item.Id == replacement.SourceId).InUse);
                string path = $"/internal/v1/application-services/{registration.ServiceId:D}";
                ManagedServiceSummary? original = await resourcesClient.GetFromJsonAsync<ManagedServiceSummary>(path, token);
                Assert.IsNotNull(original);
                using HttpResponseMessage changed = await resourcesClient.PostAsJsonAsync(path + "/state",
                    new ApplicationStateChange(original.Version, "relink", Guid.CreateVersion7(), replacement.SourceId), token);
                changed.EnsureSuccessStatusCode();
                Assert.AreEqual(ApplicationStateChangeStatus.Updated, await changed.Content.ReadFromJsonAsync<ApplicationStateChangeStatus>(cancellationToken: token));
                await ProjectAsync(registration.ServiceId, nameof(ApplicationStateChanged));
                using HttpResponseMessage newReport = await PostExternalMetricsAsync(gatewayClient, token);
                Assert.IsNull(ExportMetricsServiceResponse.Parser.ParseFrom(await newReport.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
                Assert.AreEqual(66, await verify.TraceSpans.CountAsync(token));
                Assert.IsTrue(await administration.RevokeAsync(externalSource.SourceId, Guid.CreateVersion7(), token));
            }
            gatewayClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reportKey);
            using (HttpResponseMessage revoked = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            gatewayClient.DefaultRequestHeaders.Authorization = null;
            HostApplicationBuilder idleBuilder = Host.CreateApplicationBuilder();
            idleBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            { ["Services:Observability:Url"] = observationAddress, ["Vigiloom:SelfTelemetry:Enabled"] = "true" });
            string idleName = stability ? "Vigiloom.Network" : "Vigiloom.Mcp";
            idleBuilder.AddVigiloomSelfTelemetry(idleName);
            // The test posts health reports explicitly. Keep the metrics exporter, but avoid a competing startup report.
            RemoveWorkers(idleBuilder.Services);
            using System.Diagnostics.Metrics.Meter meter = new("Microsoft.AspNetCore.Hosting");
            System.Diagnostics.Metrics.Histogram<double> duration = meter.CreateHistogram<double>("http.server.request.duration", "s");
            System.Diagnostics.Metrics.Counter<long> diagnostic = meter.CreateCounter<long>("vigiloom.test.diagnostic");
            using (IHost idleHost = idleBuilder.Build())
            {
                await idleHost.StartAsync(token);
                MeterProvider metrics = idleHost.Services.GetRequiredService<MeterProvider>();
                Assert.IsTrue(await Task.Run(() => metrics.ForceFlush(10000), token));
                Guid workerServiceId;
                await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token))
                {
                    ApplicationService worker = await db.ApplicationServices.SingleAsync(x => x.ServiceKey == idleName, token);
                    Group group = await db.Groups.SingleAsync(x => x.Name == "Self", token);
                    Assert.IsTrue(await db.ServiceGroups.AnyAsync(x => x.ServiceId == worker.Id && x.GroupId == group.Id, token));
                    workerServiceId = worker.Id;
                }
                await ProjectAsync(workerServiceId);
                duration.Record(0.1);
                diagnostic.Add(1);
                Assert.IsTrue(await Task.Run(() => metrics.ForceFlush(10000), token));
                Assert.IsTrue(await verify.MetricContexts.AnyAsync(row => row.ServiceId == workerServiceId && row.MetricName == "vigiloom.service.running", token));
                Assert.IsTrue(await verify.MetricContexts.AnyAsync(row => row.ServiceId == workerServiceId && row.MetricName == "http.server.request.duration", token));
                Assert.IsFalse(await verify.MetricContexts.AnyAsync(row => row.ServiceId == workerServiceId && row.MetricName == "vigiloom.test.diagnostic", token));
                SelfTelemetryIdentity identity = idleHost.Services.GetRequiredService<SelfTelemetryIdentity>();
                SelfHealthReport selfHealth = new(identity.ServiceName, identity.Environment, identity.InstanceId,
                    Guid.CreateVersion7(), DateTimeOffset.UtcNow, HealthCheckObservationKind.Healthy)
                {
                    Dependencies = [new(ServiceDependency.Database, true, 3, false), new(ServiceDependency.RabbitMQ, true, 2, false)]
                };
                using (HttpResponseMessage denied = await gatewayClient.PostAsJsonAsync("/internal/v1/self-health", selfHealth, token))
                    Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
                using (HttpResponseMessage sent = await client.PostAsJsonAsync("/internal/v1/self-health", selfHealth, token))
                    Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                ServiceHealthStatus? workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Healthy, workerHealth!.State);
                SelfHealthReport second = selfHealth with { InstanceId = "second-instance", ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow,
                    State = HealthCheckObservationKind.Unhealthy, Dependencies = [new(ServiceDependency.Database, false, 3000, true)] };
                using (HttpResponseMessage sent = await client.PostAsJsonAsync("/internal/v1/self-health", second, token)) Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Degraded, workerHealth!.State);
                string instancesPath = $"/internal/v1/services/{workerServiceId:D}/instances";
                ServiceInstancePage? snapshots = await client.GetFromJsonAsync<ServiceInstancePage>(instancesPath, token);
                Assert.IsNotNull(snapshots);
                Assert.HasCount(2, snapshots.Items.Single(item => item.Name == identity.InstanceId).Dependencies!);
                Assert.IsTrue(Assert.ContainsSingle(snapshots.Items.Single(item => item.Name == "second-instance").Dependencies!).TimedOut);
                await using (AsyncServiceScope scope = observation.Services.CreateAsyncScope())
                {
                    IReadOnlyList<ServiceInstanceSummary> instances = await scope.ServiceProvider.GetRequiredService<ServiceInstanceAdministration>().ListAsync(workerServiceId, 1, token);
                    Assert.AreEqual(ServiceHealthState.Healthy, instances.Single(x => x.ExternalInstanceId == identity.InstanceId).Health);
                    Assert.AreEqual(ServiceHealthState.Unhealthy, instances.Single(x => x.ExternalInstanceId == "second-instance").Health);
                }
                Guid secondTarget;
                DateTimeOffset oldEvidence = DateTimeOffset.UtcNow.AddMinutes(-2);
                await using (ServiceObservabilityDbContext db = await observationContexts.CreateDbContextAsync(token))
                {
                    secondTarget = await (from target in db.HealthTargets join instance in db.Instances on target.InstanceId equals instance.Id
                                          where target.ServiceId == workerServiceId && instance.ExternalInstanceId == "second-instance"
                                          select target.Id).SingleAsync(token);
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [EvidenceAt] = {oldEvidence}, [LastEvaluatedAt] = {oldEvidence} WHERE [TargetId] = {secondTarget}", token);
                    await db.Database.ExecuteSqlAsync($"DELETE FROM [service].[HealthStateIntervals] WHERE [TargetId] = {secondTarget} AND [EndedAt] IS NOT NULL", token);
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthStateIntervals] SET [StartedAt] = {oldEvidence} WHERE [TargetId] = {secondTarget} AND [EndedAt] IS NULL", token);
                }
                RecordingSelfHealthSink recording = new();
                await new HealthStore(observationContexts, observation.Services.GetServices<IHealthTransitionSink>().Append(recording)).ExpireDueAsync(token);
                snapshots = await client.GetFromJsonAsync<ServiceInstancePage>(instancesPath, token);
                Assert.IsNull(snapshots!.Items.Single(item => item.Name == "second-instance").Dependencies);
                Assert.Contains(x => x.TargetId == secondTarget && x.State == ServiceHealthState.Unhealthy, recording.Transitions);
                ServiceHealthHistory? history = await new HealthHistoryReader(observationContexts).ReadAsync(workerServiceId, oldEvidence.AddSeconds(1), DateTimeOffset.UtcNow.AddSeconds(-1), token);
                DateTimeOffset afterExpiry = oldEvidence.AddSeconds(66);
                Assert.AreEqual(ServiceHealthState.Unhealthy, history!.Intervals.Single(x => x.Start <= afterExpiry && x.End > afterExpiry).State);
                using (HttpResponseMessage sent = await client.PostAsJsonAsync("/internal/v1/self-health", selfHealth with { ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow, State = HealthCheckObservationKind.Unhealthy }, token))
                    Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Unhealthy, workerHealth!.State);
                using (HttpResponseMessage sent = await client.PostAsJsonAsync("/internal/v1/self-health",
                    selfHealth with { ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow }, token))
                    Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Degraded, workerHealth!.State);
                await using (AsyncServiceScope scope = observation.Services.CreateAsyncScope())
                {
                    ServiceInstanceAdministration admin = scope.ServiceProvider.GetRequiredService<ServiceInstanceAdministration>();
                    ServiceInstanceSummary secondInstance = (await admin.ListAsync(workerServiceId, 1, token))
                        .Single(x => x.ExternalInstanceId == "second-instance");
                    Assert.IsNull(secondInstance.RetiredAt);
                    Assert.AreEqual(ServiceHealthState.Unhealthy, secondInstance.Health);
                    Assert.AreEqual(InstanceChangeStatus.Updated, await admin.SetRetiredAsync(secondInstance.Id, secondInstance.Version, true, Guid.CreateVersion7(), token));
                    workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                    Assert.AreEqual(1, workerHealth!.Participants);
                    Assert.AreEqual(ServiceHealthState.Healthy, workerHealth.State);
                    using HttpResponseMessage ignored = await client.PostAsJsonAsync("/internal/v1/self-health", second with { ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow }, token);
                    Assert.AreEqual(HttpStatusCode.NotFound, ignored.StatusCode);
                    secondInstance = (await admin.ListAsync(workerServiceId, 1, token)).Single(x => x.Id == secondInstance.Id);
                    Assert.IsNotNull(secondInstance.RetiredAt);
                    ServiceHealthHistory? retainedHistory = await new HealthHistoryReader(observationContexts)
                        .ReadAsync(workerServiceId, oldEvidence.AddSeconds(1), DateTimeOffset.UtcNow.AddSeconds(-1), token);
                    Assert.IsNotNull(retainedHistory);
                    Assert.AreEqual(ServiceHealthState.Unhealthy, retainedHistory.Intervals
                        .Single(x => x.Start <= afterExpiry && x.End > afterExpiry).State);
                    RecordingSelfHealthSink afterRetirement = new();
                    await new HealthStore(observationContexts, [afterRetirement]).ExpireDueAsync(token);
                    Assert.DoesNotContain(x => x.TargetId == secondTarget, afterRetirement.Transitions);
                    Assert.AreEqual(InstanceChangeStatus.Updated, await admin.SetRetiredAsync(secondInstance.Id, secondInstance.Version, false, Guid.CreateVersion7(), token));
                }
                HealthTargetSnapshot[]? targets = await client.GetFromJsonAsync<HealthTargetSnapshot[]>($"/internal/v1/health-admin/targets?serviceId={workerServiceId:D}", token);
                Guid firstInstance;
                await using (ServiceObservabilityDbContext db = await observationContexts.CreateDbContextAsync(token))
                    firstInstance = await db.Instances.Where(x => x.ServiceId == workerServiceId && x.ExternalInstanceId == identity.InstanceId).Select(x => x.Id).SingleAsync(token);
                HealthTargetSnapshot selfTarget = targets!.Single(x => x.InstanceId == firstInstance);
                using (HttpResponseMessage changed = await client.PutAsJsonAsync($"/internal/v1/health-admin/targets/{selfTarget.Id:D}",
                    new UpdateHealthTargetCommand(new("http://127.0.0.1:8080/health/ready", 30, 5, 1, 1, true, selfTarget.Version), Guid.CreateVersion7()), token))
                    Assert.AreEqual(HealthTargetStatus.Saved, (await changed.Content.ReadFromJsonAsync<HealthTargetResult>(cancellationToken: token))!.Status);
                using (HttpResponseMessage again = await client.PostAsJsonAsync("/internal/v1/self-health", selfHealth with { ReportId = Guid.CreateVersion7() }, token))
                    Assert.AreEqual(HttpStatusCode.NotFound, again.StatusCode);
                HealthTargetSnapshot[]? afterChange = await client.GetFromJsonAsync<HealthTargetSnapshot[]>($"/internal/v1/health-admin/targets?serviceId={workerServiceId:D}", token);
                Assert.HasCount(2, afterChange!);
                await idleHost.StopAsync(token);
            }
            using HttpResponseMessage versionResponse = await client.PostAsJsonAsync("/internal/v1/public-observation/versions", new[] { serviceId }, token);
            versionResponse.EnsureSuccessStatusCode();
            PublicObservationVersions[]? versions = await versionResponse.Content.ReadFromJsonAsync<PublicObservationVersions[]>(cancellationToken: token);
            Assert.IsNotNull(versions);
            Assert.AreEqual(serviceId, versions.Single().Id);
            Assert.HasCount(8, versions[0].Service);
            Assert.HasCount(8, versions[0].Source);
            using HttpResponseMessage statuses = await client.PostAsJsonAsync("/internal/v1/public-observation/statuses", new[] { serviceId }, token);
            statuses.EnsureSuccessStatusCode();
            Dictionary<Guid, HealthStatusReader.OverviewStatus>? statusMap = await statuses.Content.ReadFromJsonAsync<Dictionary<Guid, ObservabilityHost::Vigiloom.Observability.Application.Health.HealthStatusReader.OverviewStatus>>(cancellationToken: token);
            Assert.AreEqual(ServiceHealthState.Unknown, statusMap![serviceId].Status.State);
            {
                DbContextOptions<SchedulingDbContext> targetSchedule = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operationsDb.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                await using (SchedulingDbContext db = new(targetSchedule)) await db.Database.MigrateAsync(token);
                await using AsyncServiceScope scope = observation.Services.CreateAsyncScope();
                Guid actor = Guid.CreateVersion7();
                HealthNetworkPolicySnapshot? policy = await scope.ServiceProvider.GetRequiredService<HealthNetworkPolicyAdministration>()
                    .UpdateAsync(new(["127.0.0.0/8"], ""), actor, token);
                Assert.IsNotNull(policy);
                HealthTargetResult? target = await scope.ServiceProvider.GetRequiredService<HealthTargetAdministration>()
                    .CreateAsync(new(serviceId, null, new("http://127.0.0.1:12345/health", 30, 5, 1, 1, true, "")), actor, token);
                Assert.AreEqual(HealthTargetStatus.Saved, target.Status);
                HealthStore store = new(observationContexts, observation.Services.GetServices<IHealthTransitionSink>());
                HealthLease lease = (await store.ClaimAsync(32, token)).Single(x => x.TargetId == target.Target!.Id);
                HealthWork? work = await store.LoadAsync(lease, token);
                HealthNetworkSnapshot? network = await store.NetworkAsync(token);
                Assert.IsNotNull(work);
                Assert.IsNotNull(network);
                Assert.IsTrue(await store.CommitAsync(work, network, HealthObservationKind.Unhealthy, await store.NowAsync(token), token));

                OperationsHost::Vigiloom.Operations.Work.OperationsWorkHandler handler = new(
                    operations.Services.GetRequiredService<IConfiguration>(), new NotificationWriter(), new OperationAuditWriter(), new TimelineWriter());
                await using (SqlConnection connection = new(observabilityDb.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using SqlCommand command = connection.CreateCommand();
                    command.CommandText = "SELECT Payload FROM scheduling.Outbox WHERE MessageType = 'rabbitmq.service-event' ORDER BY RowId";
                    await using SqlDataReader records = await command.ExecuteReaderAsync(token);
                    while (await records.ReadAsync(token))
                    {
                        Infrastructure.Messaging.ServiceEvent item = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(records.GetString(0))!;
                        await handler.ExecuteAsync(new(item.Kind, item.Payload, item.Id.ToString("D")), token);
                    }
                }
                await using OperationsDbContext saved = await operationContexts.CreateDbContextAsync(token);
                Assert.IsTrue(await saved.Set<ServiceHealthAlert>().AnyAsync(row => row.ServiceId == serviceId && row.RecoveredAt == null, token));
                Assert.IsTrue(await saved.Set<TimelineRecord>().AnyAsync(row => row.ResourceId == serviceId && row.Source == "service-health", token));
                Assert.IsTrue(await saved.Set<TimelineRecord>().AnyAsync(row => row.ResourceId == serviceId && row.Source == "service-trace", token));
                Assert.IsTrue(await saved.Set<TimelineRecord>().AnyAsync(row => row.ResourceId == registration.ServiceId && row.Source == "service-trace", token));
                Assert.AreEqual(1, await saved.Set<TimelineRecord>().CountAsync(row => row.ResourceId == serviceId && row.Source == "service-trace", token));
                Assert.AreEqual(1, await saved.Set<TimelineRecord>().CountAsync(row => row.ResourceId == registration.ServiceId && row.Source == "service-trace", token));
            }
            async Task ProjectAsync(Guid id, string kind = nameof(ApplicationApproved))
            {
                await using SqlConnection connection = new(resourcesDb.ConnectionString);
                await connection.OpenAsync(token);
                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = "SELECT MessageId, Payload FROM scheduling.Outbox ORDER BY RowId";
                ServiceWork? work = null;
                await using (SqlDataReader records = await command.ExecuteReaderAsync(token))
                    while (await records.ReadAsync(token))
                    {
                        Infrastructure.Messaging.ServiceEvent candidate = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(records.GetString(1))!;
                        if (candidate.Kind == kind && candidate.Payload.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase))
                            work = new ServiceWork(candidate.Kind, candidate.Payload, candidate.Id.ToString("D"));
                    }
                Assert.IsNotNull(work);
                await using AsyncServiceScope scope = observation.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IServiceWorkHandler>().ExecuteAsync(work, token);
            }
            using HttpResponseMessage anonymous = await client.GetAsync($"/api/v1/service-health/{serviceId:D}/status", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using HttpResponseMessage internalStatus = await client.GetAsync($"/internal/v1/health/{serviceId:D}/status", token);
            Assert.AreEqual(HttpStatusCode.OK, internalStatus.StatusCode);

        }, middle), outer), context.CancellationToken);
    }

    private static async Task<HttpResponseMessage> PostMetricsAsync(HttpClient client, CancellationToken token, bool useLoadMetric = false)
    {
        Resource resource = SelfResource();
        Metric metric = new() { Name = useLoadMetric ? "process.memory.working_set" : "self.test", Unit = useLoadMetric ? "By" : "",
            Gauge = new() { DataPoints = { new NumberDataPoint
            { TimeUnixNano = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000, AsDouble = useLoadMetric ? 512 : 1 } } } };
        ExportMetricsServiceRequest request = new()
        { ResourceMetrics = { new ResourceMetrics
            { Resource = resource, ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } } };
        using ByteArrayContent body = new(request.ToByteArray());
        body.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        return await client.PostAsync("/internal/v1/self-otlp/v1/metrics", body, token);
    }

    private static async Task<HttpResponseMessage> PostExternalMetricsAsync(HttpClient client, CancellationToken token, string name = "External.App", string? serviceNamespace = null, bool useLoadMetric = false)
    {
        Resource resource = ExternalResource(name);
        if (serviceNamespace is not null)
            resource.Attributes.Add(new KeyValue { Key = "service.namespace", Value = new AnyValue { StringValue = serviceNamespace } });
        Metric metric = new() { Name = useLoadMetric ? "process.memory.working_set" : "external.test", Unit = useLoadMetric ? "By" : "",
            Gauge = new() { DataPoints = { new NumberDataPoint
            { TimeUnixNano = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000, AsDouble = useLoadMetric ? 1024 : 2 } } } };
        ExportMetricsServiceRequest payload = new()
        { ResourceMetrics = { new ResourceMetrics
            { Resource = resource, ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } } };
        return await PostExternalPayloadAsync(client, "metrics", payload.ToByteArray(), token);
    }

    private static async Task<HttpResponseMessage> PostExternalPayloadAsync(HttpClient client, string signal, byte[] payload, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"/api/v1/otlp/v1/{signal}");
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        return await client.SendAsync(request, token);
    }

    private static Resource ExternalResource(string name = "External.App")
    {
        Resource resource = new();
        resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = name } });
        resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "Production" } });
        return resource;
    }

    private static Resource SelfResource()
    {
        Resource resource = new();
        resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "Vigiloom.Web" } });
        resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "Production" } });
        return resource;
    }

    private static void RemoveWorkers(IServiceCollection services)
    {
        foreach (ServiceDescriptor? descriptor in services.Where(item => item.ServiceType == typeof(IHostedService) &&
            (item.ImplementationType?.Name is "SelfHealthReporter" or "HealthWorker" or "HealthPolicyWorker" or "HealthExpiryWorker" or "WorkDispatcher" or "LineAggregationWorker" ||
             item.ImplementationFactory?.Method.Name.Contains("AddHostedTemporalWorker", StringComparison.Ordinal) == true ||
             item.ImplementationFactory?.Method.Name.Contains("AddVigiloomEventReceiver", StringComparison.Ordinal) == true)).ToArray())
            services.Remove(descriptor);
    }

    private sealed class NoopOutboxHandler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingSelfHealthSink : IHealthTransitionSink
    {
        public List<HealthTransition> Transitions { get; } = [];
        public Task RecordAsync(HealthTransition transition, System.Data.Common.DbConnection connection,
            System.Data.Common.DbTransaction transaction, CancellationToken token)
        {
            Transitions.Add(transition);
            return Task.CompletedTask;
        }
    }

    private sealed class TestApiCredential : IApiCredentialValidation
    {
        public Task<VerifiedApiCredentialResponse?> VerifyAsync(string value, CancellationToken token) =>
            Task.FromResult<VerifiedApiCredentialResponse?>(value == "valid" ? new(Guid.CreateVersion7(), "test", false) : null);
    }
}
