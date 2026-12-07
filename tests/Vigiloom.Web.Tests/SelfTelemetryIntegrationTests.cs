extern alias ObservabilityHost;
extern alias ResourcesHost;
extern alias OperationsHost;
extern alias GatewayHost;
extern alias IdentityHost;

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
            var taskQueue = "vigiloom-req48-test-" + Guid.CreateVersion7().ToString("N");
            using var resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(web =>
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
            using var resourcesClient = resources.CreateClient();
            var resourceContexts = resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            await using (var db = await resourceContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var deploymentContexts = resources.Services.GetRequiredService<IDbContextFactory<ResourceDeploymentLinksDbContext>>();
            await using (var db = await deploymentContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var scheduleOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(resourcesDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(scheduleOptions)) await db.Database.MigrateAsync(token);
            var resourceAddress = resources.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

            using var operations = new WebApplicationFactory<OperationsHost::Program>().WithWebHostBuilder(web =>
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
            using var operationsClient = operations.CreateClient();
            var operationContexts = operations.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            var logContexts = operations.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>();
            var quotaContexts = operations.Services.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>();
            await using (var db = await operationContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (var db = await logContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (var db = await quotaContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var operationsAddress = operations.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

            using var observation = new WebApplicationFactory<ObservabilityHost::Program>().WithWebHostBuilder(web =>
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
            using var client = observation.CreateClient();
            var observationContexts = observation.Services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>();
            await using (var db = await observationContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var traceQuotaContexts = observation.Services.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>();
            await using (var db = await traceQuotaContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var observationSchedule = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(observabilityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(observationSchedule)) await db.Database.MigrateAsync(token);
            var observationAddress = observation.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            resources.Services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] = observationAddress;
            using var gateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(web =>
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
            using var gatewayClient = gateway.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using (var blocked = await gatewayClient.GetAsync("/internal/v1/self-otlp/v1/metrics", token)) Assert.AreEqual(HttpStatusCode.NotFound, blocked.StatusCode);


            using (var initial = await PostMetricsAsync(client, token)) Assert.AreEqual(HttpStatusCode.OK, initial.StatusCode);
            Guid serviceId;
            Guid selfGroupId;
            await using (var db = await resourceContexts.CreateDbContextAsync(token))
            {
                var service = await db.ApplicationServices.SingleAsync(token);
                serviceId = service.Id;
                var group = await db.Groups.SingleAsync(x => x.Name == "Self", token);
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

                await using AsyncServiceScope scope = observation.Services.CreateAsyncScope();
                SourceCredentialIssue source = await scope.ServiceProvider.GetRequiredService<SourceAdministration>()
                    .IssueAsync("External stability", Guid.CreateVersion7(), token);
                using HttpResponseMessage added = await resourcesClient.PostAsJsonAsync("/internal/v1/application-services",
                    new RegisterApplicationRequest(source.SourceId, "External.App", "Production", "External.App", "", Guid.CreateVersion7()), token);
                added.EnsureSuccessStatusCode();
                RegisterApplicationResult? application = await added.Content.ReadFromJsonAsync<RegisterApplicationResult>(cancellationToken: token);
                Assert.IsNotNull(application);
                await ProjectAsync(application.ServiceId);
                using HttpResponseMessage report = await PostExternalMetricsAsync(gatewayClient, source.Secret, token, useLoadMetric: true);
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
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, identityToken) =>
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (webDb, webToken) =>
            {
                using var identity = await IdentityTestService.StartAsync(identityDb.ConnectionString, webToken);
                using var webFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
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
                using var webClient = PingTestSite.Client(webFactory);
                await PingTestSite.LoginAsync(webClient, "reader", webToken);
                using HttpResponseMessage response = await webClient.GetAsync($"/services?group={selfGroupId:D}", webToken);
                response.EnsureSuccessStatusCode();
                var page = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(webToken), webToken);
                Assert.Contains("Self", page.Body!.TextContent);
                Assert.Contains("Vigiloom.Web", page.Body.TextContent);
                var serviceLink = page.QuerySelector($"a[href='/services/{serviceId:D}?group={selfGroupId:D}']");
                Assert.IsNotNull(serviceLink);
                var row = serviceLink.Closest("tr");
                Assert.IsNotNull(row);
                string status = row.QuerySelector(".badge")?.TextContent.Trim() ?? "";
                Assert.IsFalse(string.IsNullOrWhiteSpace(status));
                Assert.AreNotEqual("無法讀取", status);
            }, identityToken), token);
            var device = new Device("Test host", "host.example", true, DateTimeOffset.UtcNow);
            await using (var db = await resourceContexts.CreateDbContextAsync(token))
            { db.Devices.Add(device); await db.SaveChangesAsync(token); }
            var instanceId = Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;
            await using (var db = await observationContexts.CreateDbContextAsync(token))
            {
                var sourceId = await db.Services.Where(x => x.Id == serviceId).Select(x => x.SourceId).SingleAsync(token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES ({instanceId},{serviceId},{sourceId},{"node"},{now},{now})", token);
            }
            var createLink = new CreateDeploymentLinkCommand(new(device.Id, instanceId, "Verified deployment"), Guid.CreateVersion7());
            using (var created = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments", createLink, token))
            {
                created.EnsureSuccessStatusCode();
                var result = await created.Content.ReadFromJsonAsync<DeploymentLinkMutationResult>(cancellationToken: token);
                Assert.AreEqual(DeploymentLinkMutationStatus.Saved, result!.Status);
                var page = await resourcesClient.GetFromJsonAsync<DeploymentLinkPage>($"/internal/v1/application-services/{serviceId:D}/deployments", token);
                var link = Assert.ContainsSingle(page!.Items);
                Assert.AreEqual(result.Id, link.Id);
                Assert.AreEqual("Test host", link.DeviceName);
                Assert.AreEqual("node", link.InstanceName);
                using (var duplicate = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments", createLink, token))
                    Assert.AreEqual(DeploymentLinkMutationStatus.Conflict, (await duplicate.Content.ReadFromJsonAsync<DeploymentLinkMutationResult>(cancellationToken: token))!.Status);
                using var end = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments/{link.Id:D}/end", new EndDeploymentLinkCommand(new(link.Version), createLink.ActorId), token);
                end.EnsureSuccessStatusCode();
                Assert.AreEqual(DeploymentLinkMutationStatus.Saved, await end.Content.ReadFromJsonAsync<DeploymentLinkMutationStatus>(cancellationToken: token));
                using (var stale = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{serviceId:D}/deployments/{link.Id:D}/end", new EndDeploymentLinkCommand(new(link.Version), createLink.ActorId), token))
                    Assert.AreEqual(DeploymentLinkMutationStatus.Conflict, await stale.Content.ReadFromJsonAsync<DeploymentLinkMutationStatus>(cancellationToken: token));
                var empty = await resourcesClient.GetFromJsonAsync<DeploymentLinkPage>($"/internal/v1/application-services/{serviceId:D}/deployments", token);
                Assert.IsEmpty(empty!.Items);
            }
            using (var remoteHttp = new HttpClient { BaseAddress = new Uri(resourceAddress) })
            {
                var remote = new RemoteDeploymentLinks(remoteHttp);
                var created = await remote.CreateAsync(serviceId, createLink.Input, createLink.ActorId, token);
                Assert.AreEqual(DeploymentLinkStatus.Saved, created.Status);
                var page = await remote.ListAsync(serviceId, 1, token);
                var link = Assert.ContainsSingle(page!.Items);
                Assert.AreEqual(created.Id, link.Id);
                Assert.AreEqual(DeploymentLinkStatus.Saved, await remote.EndAsync(serviceId, link.Id, new(link.Version), createLink.ActorId, token));
            }
            using (var accepted = await PostMetricsAsync(client, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                var body = ExportMetricsServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token));
                Assert.IsNull(body.PartialSuccess);
            }
            var nanos = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
            var resource = SelfResource();
            var span = new Span { Name = "self.test.span", TraceId = ByteString.CopyFrom(Enumerable.Repeat((byte)1, 16).ToArray()),
                SpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)2, 8).ToArray()), StartTimeUnixNano = nanos, EndTimeUnixNano = nanos };
            var traceRequest = new ExportTraceServiceRequest { ResourceSpans = { new ResourceSpans { Resource = resource,
                ScopeSpans = { new ScopeSpans { Spans = { span } } } } } };
            for (var i = 1; i < 33; i++)
            {
                var extra = span.Clone();
                extra.SpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)(i + 2), 8).ToArray());
                if (i < 3) extra.Status = new Status { Code = Status.Types.StatusCode.Error };
                traceRequest.ResourceSpans[0].ScopeSpans[0].Spans.Add(extra);
            }
            using (var traceBody = new ByteArrayContent(traceRequest.ToByteArray()))
            {
                traceBody.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                using var trace = await client.PostAsync("/internal/v1/self-otlp/v1/traces", traceBody, token);
                Assert.AreEqual(HttpStatusCode.OK, trace.StatusCode);
                Assert.IsNull(ExportTraceServiceResponse.Parser.ParseFrom(await trace.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            var logRequest = new ExportLogsServiceRequest { ResourceLogs = { new ResourceLogs { Resource = resource,
                ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { TimeUnixNano = nanos, Body = new AnyValue { StringValue = "self test" } } } } } } } };
            using (var logBody = new ByteArrayContent(logRequest.ToByteArray()))
            {
                logBody.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                using var log = await client.PostAsync("/internal/v1/self-otlp/v1/logs", logBody, token);
                Assert.AreEqual(HttpStatusCode.OK, log.StatusCode);
                Assert.IsNull(ExportLogsServiceResponse.Parser.ParseFrom(await log.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            await using (var logs = await logContexts.CreateDbContextAsync(token)) Assert.AreEqual(1, await logs.LogRecords.CountAsync(token));
            await using var verify = await observationContexts.CreateDbContextAsync(token);
            Assert.AreEqual(1, await verify.MetricPoints.CountAsync(token));
            Assert.AreEqual(33, await verify.TraceSpans.CountAsync(token));
            SourceCredentialIssue externalSource;
            await using (var scope = observation.Services.CreateAsyncScope())
                externalSource = await scope.ServiceProvider.GetRequiredService<SourceAdministration>().IssueAsync("External", Guid.CreateVersion7(), token);
            var discovered = new ServiceObservation("gateway-discovery", "test", "Gateway discovery");
            using (var denied = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            gatewayClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", externalSource.Secret);
            using (var accepted = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered, token))
                Assert.AreEqual(HttpStatusCode.NoContent, accepted.StatusCode);
            using (var namespacedDiscovery = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered with { ServiceNamespace = "payments" }, token))
                Assert.AreEqual(HttpStatusCode.NoContent, namespacedDiscovery.StatusCode);
            using (var invalidNamespace = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered with { ServiceNamespace = new string('x', 129) }, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidNamespace.StatusCode);
            await using (var db = await resourceContexts.CreateDbContextAsync(token))
                Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(x => x.SourceId == externalSource.SourceId && x.ServiceKey == "gateway-discovery", token));
            gatewayClient.DefaultRequestHeaders.Authorization = null;
            await using (var db = await resourceContexts.CreateDbContextAsync(token))
                Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(x => x.SourceId == externalSource.SourceId && x.ServiceKey == "gateway-discovery", token));
            using (var spoofed = await PostExternalMetricsAsync(gatewayClient, externalSource.Secret, token, "Vigiloom.Web"))
            {
                Assert.AreEqual(HttpStatusCode.OK, spoofed.StatusCode);
                Assert.AreEqual(1L, ExportMetricsServiceResponse.Parser.ParseFrom(await spoofed.Content.ReadAsByteArrayAsync(token)).PartialSuccess.RejectedDataPoints);
            }
            using (var pending = await PostExternalMetricsAsync(gatewayClient, externalSource.Secret, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, pending.StatusCode);
                Assert.AreEqual(1L, ExportMetricsServiceResponse.Parser.ParseFrom(await pending.Content.ReadAsByteArrayAsync(token)).PartialSuccess.RejectedDataPoints);
            }
            using (var namespaced = await PostExternalMetricsAsync(gatewayClient, externalSource.Secret, token, serviceNamespace: "payments"))
            {
                Assert.AreEqual(HttpStatusCode.OK, namespaced.StatusCode);
                Assert.AreEqual(1L, ExportMetricsServiceResponse.Parser.ParseFrom(await namespaced.Content.ReadAsByteArrayAsync(token)).PartialSuccess.RejectedDataPoints);
            }
            await using (var db = await resourceContexts.CreateDbContextAsync(token))
                Assert.IsFalse(await db.ApplicationCandidates.AnyAsync(x => x.SourceId == externalSource.SourceId, token));
            Assert.AreEqual(1, await verify.MetricPoints.CountAsync(token));
            using var registerResponse = await resourcesClient.PostAsJsonAsync("/internal/v1/application-services",
                new RegisterApplicationRequest(externalSource.SourceId, "External.App", "Production", "External.App", "", Guid.CreateVersion7()), token);
            registerResponse.EnsureSuccessStatusCode();
            var registration = await registerResponse.Content.ReadFromJsonAsync<RegisterApplicationResult>(cancellationToken: token);
            Assert.IsNotNull(registration);
            Assert.IsTrue(registration.Created);
            await ProjectAsync(registration.ServiceId);
            using (var configured = await client.PostAsJsonAsync("/internal/v1/health-admin/targets",
                new CreateHealthTargetCommand(new(registration.ServiceId, null,
                    new("", 30, 5, 1, 1, true, "", HealthCollectionMode.Push)), Guid.CreateVersion7()), token))
            {
                configured.EnsureSuccessStatusCode();
                var target = await configured.Content.ReadFromJsonAsync<HealthTargetResult>(cancellationToken: token);
                Assert.AreEqual(HealthTargetStatus.Saved, target!.Status);
                var report = new PushHealthReport(Guid.CreateVersion7(), DateTimeOffset.UtcNow, HealthCheckObservationKind.Healthy);
                using (var denied = await gatewayClient.PostAsJsonAsync($"/api/v1/health-reports/{target.Target!.Id:D}", report, token))
                    Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                gatewayClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", externalSource.Secret);
                using var pushed = await gatewayClient.PostAsJsonAsync($"/api/v1/health-reports/{target.Target!.Id:D}", report, token);
                Assert.AreEqual(HttpStatusCode.NoContent, pushed.StatusCode);
                using var repeated = await gatewayClient.PostAsJsonAsync($"/api/v1/health-reports/{target.Target.Id:D}", report, token);
                Assert.AreEqual(HttpStatusCode.NoContent, repeated.StatusCode);
                gatewayClient.DefaultRequestHeaders.Authorization = null;
                var status = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{registration.ServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Healthy, status!.State);
            }
            using (var accepted = await PostExternalMetricsAsync(gatewayClient, externalSource.Secret, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                Assert.IsNull(ExportMetricsServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            Assert.AreEqual(2, await verify.MetricPoints.CountAsync(token));
            var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            await using (var db = await observationContexts.CreateDbContextAsync(token))
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [service].[Services] SET [ApprovedAt] = {start.AddMinutes(-1)} WHERE [Id] = {registration.ServiceId}", token);
            var timestamp = (ulong)start.AddSeconds(10).ToUnixTimeMilliseconds() * 1_000_000;
            var gauge = new Metric { Name = "load", Gauge = new Gauge { DataPoints = { new NumberDataPoint { TimeUnixNano = timestamp, AsDouble = 3.5 } } } };
            var payload = new ExportMetricsServiceRequest { ResourceMetrics = { new ResourceMetrics { Resource = ExternalResource(), SchemaUrl = "resource-v1",
                ScopeMetrics = { new ScopeMetrics { Scope = new InstrumentationScope { Name = "meter" }, SchemaUrl = "scope-v1", Metrics = { gauge } } } } } };
            using (var ingested = await PostExternalPayloadAsync(gatewayClient, "metrics", externalSource.Secret, payload.ToByteArray(), token))
                Assert.AreEqual(HttpStatusCode.OK, ingested.StatusCode);
            Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(observationContexts).MaterializeAsync(registration.ServiceId, start, token));
            using (var reader = observation.CreateClient())
            {
                reader.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
                reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_valid");
                var prefix = $"/api/v1/service-telemetry/{registration.ServiceId:D}/metrics/windows";
                var from = Uri.EscapeDataString(start.ToString("O"));
                var until = Uri.EscapeDataString(start.AddMinutes(5).ToString("O"));
                var windows = await reader.GetFromJsonAsync<MetricRollupWindowPage>($"{prefix}?from={from}&to={until}", token);
                var window = Assert.ContainsSingle(windows!.Items);
                var query = $"start={from}&version={Uri.EscapeDataString(window.VersionToken)}";
                using var response = await reader.GetAsync($"{prefix}/payload?{query}", token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var decoded = ResourceMetrics.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(token));
                Assert.AreEqual("resource-v1", decoded.SchemaUrl);
                var decodedScope = Assert.ContainsSingle(decoded.ScopeMetrics);
                Assert.AreEqual("scope-v1", decodedScope.SchemaUrl);
                Assert.AreEqual("meter", decodedScope.Scope.Name);
                var point = Assert.ContainsSingle(Assert.ContainsSingle(decodedScope.Metrics).Gauge.DataPoints);
                Assert.AreEqual(timestamp, point.TimeUnixNano);
                Assert.AreEqual(3.5, point.AsDouble);
            }
            var externalNanos = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
            var externalTrace = traceRequest.Clone();
            externalTrace.ResourceSpans[0].Resource = ExternalResource();
            foreach (var externalSpan in externalTrace.ResourceSpans[0].ScopeSpans[0].Spans)
            {
                externalSpan.StartTimeUnixNano = externalNanos;
                externalSpan.EndTimeUnixNano = externalNanos;
            }
            using (var accepted = await PostExternalPayloadAsync(gatewayClient, "traces", externalSource.Secret, externalTrace.ToByteArray(), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                Assert.IsNull(ExportTraceServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            var externalLog = logRequest.Clone();
            externalLog.ResourceLogs[0].Resource = ExternalResource();
            externalLog.ResourceLogs[0].ScopeLogs[0].LogRecords[0].TimeUnixNano = externalNanos;
            using (var accepted = await PostExternalPayloadAsync(gatewayClient, "logs", externalSource.Secret, externalLog.ToByteArray(), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                Assert.IsNull(ExportLogsServiceResponse.Parser.ParseFrom(await accepted.Content.ReadAsByteArrayAsync(token)).PartialSuccess);
            }
            Assert.AreEqual(66, await verify.TraceSpans.CountAsync(token));
            await using (var logs = await logContexts.CreateDbContextAsync(token)) Assert.AreEqual(2, await logs.LogRecords.CountAsync(token));
            var observationConfig = observation.Services.GetRequiredService<IConfiguration>();
            observationConfig["Services:Operations:Url"] = "http://127.0.0.1:1";
            try
            {
                using var unavailable = await PostExternalPayloadAsync(gatewayClient, "logs", externalSource.Secret, externalLog.ToByteArray(), token);
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            }
            finally { observationConfig["Services:Operations:Url"] = operationsAddress; }
            await using (var logs = await logContexts.CreateDbContextAsync(token)) Assert.AreEqual(2, await logs.LogRecords.CountAsync(token));
            foreach (var action in new[] { "archive", "restore", "resume" })
            {
                var current = await resourcesClient.GetFromJsonAsync<ManagedServiceSummary>($"/internal/v1/application-services/{registration.ServiceId:D}", token);
                Assert.IsNotNull(current);
                using var changed = await resourcesClient.PostAsJsonAsync($"/internal/v1/application-services/{registration.ServiceId:D}/state",
                    new ApplicationStateChange(current.Version, action, Guid.CreateVersion7()), token);
                changed.EnsureSuccessStatusCode();
                Assert.AreEqual(ApplicationStateChangeStatus.Updated, await changed.Content.ReadFromJsonAsync<ApplicationStateChangeStatus>(cancellationToken: token));
                await ProjectAsync(registration.ServiceId, nameof(ApplicationStateChanged));
                await using (var db = await observationContexts.CreateDbContextAsync(token))
                {
                    var row = await db.Services.AsNoTracking().SingleAsync(x => x.Id == registration.ServiceId, token);
                    Assert.AreEqual(action == "archive", row.ArchivedAt is not null);
                    Assert.AreEqual(action != "resume", row.RevokedAt is not null);
                }
                using var reception = await PostExternalMetricsAsync(gatewayClient, externalSource.Secret, token);
                Assert.AreEqual(HttpStatusCode.OK, reception.StatusCode);
                var result = ExportMetricsServiceResponse.Parser.ParseFrom(await reception.Content.ReadAsByteArrayAsync(token));
                if (action == "resume") Assert.IsNull(result.PartialSuccess);
                else Assert.AreEqual(1L, result.PartialSuccess.RejectedDataPoints);
            }
            await using (var scope = observation.Services.CreateAsyncScope())
                Assert.IsTrue(await scope.ServiceProvider.GetRequiredService<SourceAdministration>().RevokeAsync(externalSource.SourceId, Guid.CreateVersion7(), token));
            using (var revoked = await PostExternalMetricsAsync(gatewayClient, externalSource.Secret, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            gatewayClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", externalSource.Secret);
            using (var revoked = await gatewayClient.PostAsJsonAsync("/api/v1/service-discovery/observations", discovered, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            gatewayClient.DefaultRequestHeaders.Authorization = null;
            var idleBuilder = Host.CreateApplicationBuilder();
            idleBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            { ["Services:Observability:Url"] = observationAddress, ["Vigiloom:SelfTelemetry:Enabled"] = "true" });
            idleBuilder.AddVigiloomSelfTelemetry("Vigiloom.Network");
            using var meter = new System.Diagnostics.Metrics.Meter("Microsoft.AspNetCore.Hosting");
            var duration = meter.CreateHistogram<double>("http.server.request.duration", "s");
            var diagnostic = meter.CreateCounter<long>("vigiloom.test.diagnostic");
            using (var idleHost = idleBuilder.Build())
            {
                await idleHost.StartAsync(token);
                var metrics = idleHost.Services.GetRequiredService<MeterProvider>();
                Assert.IsTrue(await Task.Run(() => metrics.ForceFlush(10000), token));
                Guid workerServiceId;
                await using (var db = await resourceContexts.CreateDbContextAsync(token))
                {
                    var worker = await db.ApplicationServices.SingleAsync(x => x.ServiceKey == "Vigiloom.Network", token);
                    var group = await db.Groups.SingleAsync(x => x.Name == "Self", token);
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
                var identity = idleHost.Services.GetRequiredService<SelfTelemetryIdentity>();
                var selfHealth = new SelfHealthReport(identity.ServiceName, identity.Environment, identity.InstanceId,
                    Guid.CreateVersion7(), DateTimeOffset.UtcNow, HealthCheckObservationKind.Healthy);
                using (var denied = await gatewayClient.PostAsJsonAsync("/internal/v1/self-health", selfHealth, token))
                    Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
                using (var sent = await client.PostAsJsonAsync("/internal/v1/self-health", selfHealth, token))
                    Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                var workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Healthy, workerHealth!.State);
                var second = selfHealth with { InstanceId = "second-instance", ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow, State = HealthCheckObservationKind.Unhealthy };
                using (var sent = await client.PostAsJsonAsync("/internal/v1/self-health", second, token)) Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Degraded, workerHealth!.State);
                await using (var scope = observation.Services.CreateAsyncScope())
                {
                    var instances = await scope.ServiceProvider.GetRequiredService<ServiceInstanceAdministration>().ListAsync(workerServiceId, 1, token);
                    Assert.AreEqual(ServiceHealthState.Healthy, instances.Single(x => x.ExternalInstanceId == identity.InstanceId).Health);
                    Assert.AreEqual(ServiceHealthState.Unhealthy, instances.Single(x => x.ExternalInstanceId == "second-instance").Health);
                }
                Guid secondTarget;
                var oldEvidence = DateTimeOffset.UtcNow.AddMinutes(-2);
                await using (var db = await observationContexts.CreateDbContextAsync(token))
                {
                    secondTarget = await (from target in db.HealthTargets join instance in db.Instances on target.InstanceId equals instance.Id
                                          where target.ServiceId == workerServiceId && instance.ExternalInstanceId == "second-instance"
                                          select target.Id).SingleAsync(token);
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [service].[HealthSchedules] SET [EvidenceAt] = {oldEvidence}, [LastEvaluatedAt] = {oldEvidence} WHERE [TargetId] = {secondTarget}", token);
                    await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM [service].[HealthStateIntervals] WHERE [TargetId] = {secondTarget} AND [EndedAt] IS NOT NULL", token);
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [service].[HealthStateIntervals] SET [StartedAt] = {oldEvidence} WHERE [TargetId] = {secondTarget} AND [EndedAt] IS NULL", token);
                }
                var recording = new RecordingSelfHealthSink();
                await new HealthStore(observationContexts, observation.Services.GetServices<IHealthTransitionSink>().Append(recording)).ExpireDueAsync(token);
                Assert.IsTrue(recording.Transitions.Any(x => x.TargetId == secondTarget && x.State == ServiceHealthState.Unhealthy));
                var history = await new HealthHistoryReader(observationContexts).ReadAsync(workerServiceId, oldEvidence.AddSeconds(1), DateTimeOffset.UtcNow.AddSeconds(-1), token);
                var afterExpiry = oldEvidence.AddSeconds(66);
                Assert.AreEqual(ServiceHealthState.Unhealthy, history!.Intervals.Single(x => x.Start <= afterExpiry && x.End > afterExpiry).State);
                using (var sent = await client.PostAsJsonAsync("/internal/v1/self-health", selfHealth with { ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow, State = HealthCheckObservationKind.Unhealthy }, token))
                    Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Unhealthy, workerHealth!.State);
                using (HttpResponseMessage sent = await client.PostAsJsonAsync("/internal/v1/self-health",
                    selfHealth with { ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow }, token))
                    Assert.AreEqual(HttpStatusCode.NoContent, sent.StatusCode);
                workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                Assert.AreEqual(ServiceHealthState.Degraded, workerHealth!.State);
                await using (var scope = observation.Services.CreateAsyncScope())
                {
                    var admin = scope.ServiceProvider.GetRequiredService<ServiceInstanceAdministration>();
                    ServiceInstanceSummary secondInstance = (await admin.ListAsync(workerServiceId, 1, token))
                        .Single(x => x.ExternalInstanceId == "second-instance");
                    Assert.IsNull(secondInstance.RetiredAt);
                    Assert.AreEqual(ServiceHealthState.Unhealthy, secondInstance.Health);
                    Assert.AreEqual(InstanceChangeStatus.Updated, await admin.SetRetiredAsync(secondInstance.Id, secondInstance.Version, true, Guid.CreateVersion7(), token));
                    workerHealth = await client.GetFromJsonAsync<ServiceHealthStatus>($"/internal/v1/health/{workerServiceId:D}/status", token);
                    Assert.AreEqual(1, workerHealth!.Participants);
                    Assert.AreEqual(ServiceHealthState.Healthy, workerHealth.State);
                    using var ignored = await client.PostAsJsonAsync("/internal/v1/self-health", second with { ReportId = Guid.CreateVersion7(), ObservedAt = DateTimeOffset.UtcNow }, token);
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
                    Assert.IsFalse(afterRetirement.Transitions.Any(x => x.TargetId == secondTarget));
                    Assert.AreEqual(InstanceChangeStatus.Updated, await admin.SetRetiredAsync(secondInstance.Id, secondInstance.Version, false, Guid.CreateVersion7(), token));
                }
                var targets = await client.GetFromJsonAsync<HealthTargetSnapshot[]>($"/internal/v1/health-admin/targets?serviceId={workerServiceId:D}", token);
                Guid firstInstance;
                await using (var db = await observationContexts.CreateDbContextAsync(token))
                    firstInstance = await db.Instances.Where(x => x.ServiceId == workerServiceId && x.ExternalInstanceId == identity.InstanceId).Select(x => x.Id).SingleAsync(token);
                var selfTarget = targets!.Single(x => x.InstanceId == firstInstance);
                using (var changed = await client.PutAsJsonAsync($"/internal/v1/health-admin/targets/{selfTarget.Id:D}",
                    new UpdateHealthTargetCommand(new("http://127.0.0.1:8080/health/ready", 30, 5, 1, 1, true, selfTarget.Version), Guid.CreateVersion7()), token))
                    Assert.AreEqual(HealthTargetStatus.Saved, (await changed.Content.ReadFromJsonAsync<HealthTargetResult>(cancellationToken: token))!.Status);
                using (var again = await client.PostAsJsonAsync("/internal/v1/self-health", selfHealth with { ReportId = Guid.CreateVersion7() }, token))
                    Assert.AreEqual(HttpStatusCode.NotFound, again.StatusCode);
                var afterChange = await client.GetFromJsonAsync<HealthTargetSnapshot[]>($"/internal/v1/health-admin/targets?serviceId={workerServiceId:D}", token);
                Assert.HasCount(2, afterChange!);
                await idleHost.StopAsync(token);
            }
            using var versionResponse = await client.PostAsJsonAsync("/internal/v1/public-observation/versions", new[] { serviceId }, token);
            versionResponse.EnsureSuccessStatusCode();
            var versions = await versionResponse.Content.ReadFromJsonAsync<PublicObservationVersions[]>(cancellationToken: token);
            Assert.IsNotNull(versions);
            Assert.AreEqual(serviceId, versions.Single().Id);
            Assert.HasCount(8, versions[0].Service);
            Assert.HasCount(8, versions[0].Source);
            using var statuses = await client.PostAsJsonAsync("/internal/v1/public-observation/statuses", new[] { serviceId }, token);
            statuses.EnsureSuccessStatusCode();
            var statusMap = await statuses.Content.ReadFromJsonAsync<Dictionary<Guid, ObservabilityHost::Vigiloom.Observability.Application.Health.HealthStatusReader.OverviewStatus>>(cancellationToken: token);
            Assert.AreEqual(ServiceHealthState.Unknown, statusMap![serviceId].Status.State);
            {
                var targetSchedule = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operationsDb.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                await using (var db = new SchedulingDbContext(targetSchedule)) await db.Database.MigrateAsync(token);
                await using var scope = observation.Services.CreateAsyncScope();
                var actor = Guid.CreateVersion7();
                var policy = await scope.ServiceProvider.GetRequiredService<HealthNetworkPolicyAdministration>()
                    .UpdateAsync(new(["127.0.0.0/8"], ""), actor, token);
                Assert.IsNotNull(policy);
                var target = await scope.ServiceProvider.GetRequiredService<HealthTargetAdministration>()
                    .CreateAsync(new(serviceId, null, new("http://127.0.0.1:12345/health", 30, 5, 1, 1, true, "")), actor, token);
                Assert.AreEqual(HealthTargetStatus.Saved, target.Status);
                var store = new HealthStore(observationContexts, observation.Services.GetServices<IHealthTransitionSink>());
                var lease = (await store.ClaimAsync(32, token)).Single(x => x.TargetId == target.Target!.Id);
                var work = await store.LoadAsync(lease, token);
                var network = await store.NetworkAsync(token);
                Assert.IsNotNull(work);
                Assert.IsNotNull(network);
                Assert.IsTrue(await store.CommitAsync(work, network, HealthObservationKind.Unhealthy, await store.NowAsync(token), token));

                var handler = new OperationsHost::Vigiloom.Operations.Work.OperationsWorkHandler(
                    operations.Services.GetRequiredService<IConfiguration>(), new NotificationWriter(), new OperationAuditWriter(), new TimelineWriter());
                await using (var connection = new SqlConnection(observabilityDb.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT Payload FROM scheduling.Outbox WHERE MessageType = 'rabbitmq.service-event' ORDER BY RowId";
                    await using var records = await command.ExecuteReaderAsync(token);
                    while (await records.ReadAsync(token))
                    {
                        var item = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(records.GetString(0))!;
                        await handler.ExecuteAsync(new(item.Kind, item.Payload, item.Id.ToString("D")), token);
                    }
                }
                await using var saved = await operationContexts.CreateDbContextAsync(token);
                Assert.IsTrue(await saved.Set<ServiceHealthAlert>().AnyAsync(row => row.ServiceId == serviceId && row.RecoveredAt == null, token));
                Assert.IsTrue(await saved.Set<TimelineRecord>().AnyAsync(row => row.ResourceId == serviceId && row.Source == "service-health", token));
                Assert.IsTrue(await saved.Set<TimelineRecord>().AnyAsync(row => row.ResourceId == serviceId && row.Source == "service-trace", token));
                Assert.IsTrue(await saved.Set<TimelineRecord>().AnyAsync(row => row.ResourceId == registration.ServiceId && row.Source == "service-trace", token));
                Assert.AreEqual(1, await saved.Set<TimelineRecord>().CountAsync(row => row.ResourceId == serviceId && row.Source == "service-trace", token));
                Assert.AreEqual(1, await saved.Set<TimelineRecord>().CountAsync(row => row.ResourceId == registration.ServiceId && row.Source == "service-trace", token));
            }
            async Task ProjectAsync(Guid id, string kind = nameof(ApplicationApproved))
            {
                await using var connection = new SqlConnection(resourcesDb.ConnectionString);
                await connection.OpenAsync(token);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT MessageId, Payload FROM scheduling.Outbox ORDER BY RowId";
                ServiceWork? work = null;
                await using (var records = await command.ExecuteReaderAsync(token))
                    while (await records.ReadAsync(token))
                    {
                        var candidate = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>(records.GetString(1))!;
                        if (candidate.Kind == kind && candidate.Payload.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase))
                            work = new ServiceWork(candidate.Kind, candidate.Payload, candidate.Id.ToString("D"));
                    }
                Assert.IsNotNull(work);
                await using var scope = observation.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IServiceWorkHandler>().ExecuteAsync(work, token);
            }
            using var anonymous = await client.GetAsync($"/api/v1/service-health/{serviceId:D}/status", token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using var internalStatus = await client.GetAsync($"/internal/v1/health/{serviceId:D}/status", token);
            Assert.AreEqual(HttpStatusCode.OK, internalStatus.StatusCode);

        }, middle), outer), context.CancellationToken);
    }

    private static async Task<HttpResponseMessage> PostMetricsAsync(HttpClient client, CancellationToken token, bool useLoadMetric = false)
    {
        var resource = SelfResource();
        Metric metric = new() { Name = useLoadMetric ? "process.memory.working_set" : "self.test", Unit = useLoadMetric ? "By" : "",
            Gauge = new() { DataPoints = { new NumberDataPoint
            { TimeUnixNano = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000, AsDouble = useLoadMetric ? 512 : 1 } } } };
        var request = new ExportMetricsServiceRequest { ResourceMetrics = { new ResourceMetrics
            { Resource = resource, ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } } };
        using var body = new ByteArrayContent(request.ToByteArray());
        body.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        return await client.PostAsync("/internal/v1/self-otlp/v1/metrics", body, token);
    }

    private static async Task<HttpResponseMessage> PostExternalMetricsAsync(HttpClient client, string secret, CancellationToken token, string name = "External.App", string? serviceNamespace = null, bool useLoadMetric = false)
    {
        var resource = ExternalResource(name);
        if (serviceNamespace is not null)
            resource.Attributes.Add(new KeyValue { Key = "service.namespace", Value = new AnyValue { StringValue = serviceNamespace } });
        Metric metric = new() { Name = useLoadMetric ? "process.memory.working_set" : "external.test", Unit = useLoadMetric ? "By" : "",
            Gauge = new() { DataPoints = { new NumberDataPoint
            { TimeUnixNano = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000, AsDouble = useLoadMetric ? 1024 : 2 } } } };
        var payload = new ExportMetricsServiceRequest { ResourceMetrics = { new ResourceMetrics
            { Resource = resource, ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } } };
        return await PostExternalPayloadAsync(client, "metrics", secret, payload.ToByteArray(), token);
    }

    private static async Task<HttpResponseMessage> PostExternalPayloadAsync(HttpClient client, string signal, string secret, byte[] payload, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/otlp/v1/{signal}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        return await client.SendAsync(request, token);
    }

    private static Resource ExternalResource(string name = "External.App")
    {
        var resource = new Resource();
        resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = name } });
        resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "Production" } });
        return resource;
    }

    private static Resource SelfResource()
    {
        var resource = new Resource();
        resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "Vigiloom.Web" } });
        resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "Production" } });
        return resource;
    }

    private static void RemoveWorkers(IServiceCollection services)
    {
        foreach (var descriptor in services.Where(item => item.ServiceType == typeof(IHostedService) &&
            (item.ImplementationType?.Name is "HealthWorker" or "HealthPolicyWorker" or "HealthExpiryWorker" or "WorkDispatcher" or "LineAggregationWorker" ||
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
