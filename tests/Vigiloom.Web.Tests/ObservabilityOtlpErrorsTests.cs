extern alias ObservabilityHost;

using System.Net;
using System.Net.Http.Json;
using System.Data.Common;
using Vigiloom.Contracts.Services;
using Vigiloom.BuildingBlocks.Retention;
using Vigiloom.Contracts.Operations;
using Vigiloom.BuildingBlocks.Operations;
using ObservabilityHost::Vigiloom.Observability.Application.Telemetry.Retention;
using ObservabilityHost::Vigiloom.Observability.Application;
using ObservabilityHost::Vigiloom.Observability.Application.Health;
using ObservabilityHost::Vigiloom.Observability.Application.Telemetry;
using ObservabilityHost::Vigiloom.Observability.Domain;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using ObservabilityHost::Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class ObservabilityOtlpErrorsTests(TestContext context)
{
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task InternalTelemetryCreatesOneSharedSource() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<ObservabilityHost::Program> host = new WebApplicationFactory<ObservabilityHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Observability"] = database.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    RemoveWorkers(services);
                    services.RemoveAll<IDbContextFactory<ServiceObservabilityDbContext>>();
                    services.RemoveAll<DbContextOptions<ServiceObservabilityDbContext>>();
                    services.AddPooledDbContextFactory<ServiceObservabilityDbContext>(options => options.UseSqlServer(database.ConnectionString,
                        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")));
                });
            });
            using HttpClient client = host.CreateClient();
            IDbContextFactory<ServiceObservabilityDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>();
            await using (ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            using ByteArrayContent firstBody = new([]);
            using ByteArrayContent secondBody = new([]);
            HttpResponseMessage[] results = await Task.WhenAll(client.PostAsync("/internal/v1/self-otlp/v1/metrics", firstBody, token),
                client.PostAsync("/internal/v1/self-otlp/v1/metrics", secondBody, token));
            foreach (HttpResponseMessage? result in results)
            {
                Assert.AreEqual(HttpStatusCode.UnsupportedMediaType, result.StatusCode);
                result.Dispose();
            }
            await using ServiceObservabilityDbContext verify = await contexts.CreateDbContextAsync(token);
            Assert.AreEqual(1, await verify.Sources.CountAsync(source => source.IsSelf, token));
        }, context.CancellationToken);

    [TestMethod]
    public async Task AuthenticationFailuresUseOtlpResponses()
    {
        using WebApplicationFactory<ObservabilityHost::Program> host = new WebApplicationFactory<ObservabilityHost::Program>().WithWebHostBuilder(web =>
        {
            web.UseSetting("Hangfire:Enabled", "false");
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Observability"] = "Server=127.0.0.1,1;Database=Vigiloom_Unavailable;User Id=test;Password=test;Connect Timeout=1;TrustServerCertificate=true"
            }));
            web.ConfigureTestServices(services =>
            {
                RemoveWorkers(services);
                services.RemoveAll<IDbContextFactory<ServiceObservabilityDbContext>>();
                services.RemoveAll<DbContextOptions<ServiceObservabilityDbContext>>();
                services.AddPooledDbContextFactory<ServiceObservabilityDbContext>(options => options.UseSqlServer(
                    "Server=127.0.0.1,1;Database=Vigiloom_Unavailable;User Id=test;Password=test;Connect Timeout=1;TrustServerCertificate=true"));
            });
        });
        using HttpClient client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using HttpResponseMessage telemetry = await client.GetAsync($"/api/v1/service-telemetry/{Guid.CreateVersion7():D}/logs?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z", context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, telemetry.StatusCode);
        Assert.IsTrue(telemetry.Headers.CacheControl?.NoStore);
        using HttpResponseMessage missing = await client.PostAsync("/api/v1/otlp/v1/metrics", new ByteArrayContent([]), context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.AreEqual("application/x-protobuf", missing.Content.Headers.ContentType?.MediaType);

        string secret = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"vls_{Guid.CreateVersion7():D}.{secret}");
        using HttpResponseMessage unavailable = await client.PostAsync("/api/v1/otlp/v1/metrics", new ByteArrayContent([]), context.CancellationToken);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.AreEqual("application/x-protobuf", unavailable.Content.Headers.ContentType?.MediaType);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task RetentionEndpointsUseTheObservationPolicyAndOperationsCount() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            RecordingAudit audit = new();
            using WebApplicationFactory<ObservabilityHost::Program> host = new WebApplicationFactory<ObservabilityHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Observability"] = database.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    RemoveWorkers(services);
                    services.RemoveAll<IDbContextFactory<ServiceObservabilityDbContext>>();
                    services.RemoveAll<DbContextOptions<ServiceObservabilityDbContext>>();
                    services.AddPooledDbContextFactory<ServiceObservabilityDbContext>(options => options.UseSqlServer(database.ConnectionString,
                        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")));
                    services.RemoveAll<IApplicationLogRetentionCounter>();
                    services.AddSingleton<IApplicationLogRetentionCounter, LogCount>();
                    services.RemoveAll<IHostLogRetention>();
                    services.AddSingleton<IHostLogRetention, EmptyHostLogs>();
                    services.RemoveAll<IOperationAuditWriter<OperationAudit>>();
                    services.AddSingleton<IOperationAuditWriter<OperationAudit>>(audit);
                });
            });
            using HttpClient client = host.CreateClient();
            IDbContextFactory<ServiceObservabilityDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>();
            await using (ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IDbContextFactory<LogAdmissionDbContext> quotaContexts = host.Services.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>();
            await using (LogAdmissionDbContext quotaDb = await quotaContexts.CreateDbContextAsync(token)) await quotaDb.Database.MigrateAsync(token);
            LogQuotaSettings? traceQuota = await client.GetFromJsonAsync<Vigiloom.Contracts.Operations.LogQuotaSettings>("/internal/v1/trace-quota", token);
            Assert.IsNotNull(traceQuota);
            using HttpResponseMessage updateTrace = await client.PutAsJsonAsync("/internal/v1/trace-quota", new UpdateTraceQuotaCommand(
                traceQuota with { SourceRate = 25, SourceBurst = 50, GlobalRate = 100, GlobalBurst = 200 }, Guid.CreateVersion7()), token);
            updateTrace.EnsureSuccessStatusCode();
            Assert.AreEqual(25, (await client.GetFromJsonAsync<Vigiloom.Contracts.Operations.LogQuotaSettings>("/internal/v1/trace-quota", token))!.SourceRate);
            TelemetryRetentionSnapshot? policy = await client.GetFromJsonAsync<TelemetryRetentionSnapshot>("/internal/v1/telemetry-retention", token);
            Assert.IsNotNull(policy);
            Guid actor = Guid.CreateVersion7();
            TelemetryRetentionPreviewRequest previewRequest = new(45, 7, policy.Version);
            using HttpResponseMessage previewResponse = await client.PostAsJsonAsync("/internal/v1/telemetry-retention/preview", new TelemetryRetentionPreviewCommand(actor, previewRequest), token);
            previewResponse.EnsureSuccessStatusCode();
            TelemetryRetentionPreview? preview = await previewResponse.Content.ReadFromJsonAsync<TelemetryRetentionPreview>(cancellationToken: token);
            Assert.IsNotNull(preview);
            Assert.AreEqual(23L, preview.Logs);
            using HttpResponseMessage update = await client.PutAsJsonAsync("/internal/v1/telemetry-retention", new TelemetryRetentionUpdateCommand(actor,
                new TelemetryRetentionInput(45, 7, policy.Version, preview.ConfirmationToken)), token);
            update.EnsureSuccessStatusCode();
            Assert.AreEqual(45, (await client.GetFromJsonAsync<TelemetryRetentionSnapshot>("/internal/v1/telemetry-retention", token))!.LogDays);
            Assert.AreEqual(actor, audit.Actor);
            using HttpResponseMessage issue = await client.PostAsJsonAsync("/internal/v1/observation-sources", new IssueServiceSourceCommand("Example", actor), token);
            issue.EnsureSuccessStatusCode();
            SourceCredentialIssue? credential = await issue.Content.ReadFromJsonAsync<SourceCredentialIssue>(cancellationToken: token);
            Assert.IsNotNull(credential);
            ServiceSourceSummary[]? sources = await client.GetFromJsonAsync<ServiceSourceSummary[]>("/internal/v1/observation-sources", token);
            ServiceSourceSummary source = sources!.Single(item => item.Id == credential.SourceId);
            using HttpResponseMessage rotate = await client.PostAsJsonAsync($"/internal/v1/observation-sources/{source.Id:D}/rotate",
                new RotateServiceSourceCommand(Convert.FromBase64String(source.Version), actor), token);
            rotate.EnsureSuccessStatusCode();
            SourceRotationResult? rotated = await rotate.Content.ReadFromJsonAsync<SourceRotationResult>(cancellationToken: token);
            Assert.AreEqual(SourceRotationStatus.Rotated, rotated!.Status);
            using IServiceScope scope = host.Services.CreateScope();
            SourceCredentials auth = scope.ServiceProvider.GetRequiredService<SourceCredentials>();
            Assert.IsNull(await auth.AuthenticateVersionedAsync(credential.Secret, token));
            Assert.IsNotNull(await auth.AuthenticateVersionedAsync(rotated.Credential, token));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService monitor = new(new ServiceCandidate(source.Id, "collector", "prod", "Collector", now), now);
            await using (ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token))
            {
                db.Services.Add(monitor);
                await db.SaveChangesAsync(token);
            }
            await using (ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                LogAdmissionResult admitted = await TraceAdmission.AdmitAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
                    [new TraceSource(source.Id, monitor.Id, 1)], token);
                Assert.AreEqual(LogAdmissionStatus.Accepted, admitted.Status);
                await tx.CommitAsync(token);
            }
            HealthNetworkPolicySnapshot? networks = await client.GetFromJsonAsync<HealthNetworkPolicySnapshot>("/internal/v1/health-admin/networks", token);
            Assert.IsNotNull(networks);
            using HttpResponseMessage saveNetworks = await client.PutAsJsonAsync("/internal/v1/health-admin/networks",
                new UpdateHealthNetworkCommand(new HealthNetworkPolicyInput(["10.0.0.0/8"], networks.Version), actor), token);
            saveNetworks.EnsureSuccessStatusCode();
            HealthNetworkPolicySnapshot? savedNetworks = await saveNetworks.Content.ReadFromJsonAsync<HealthNetworkPolicySnapshot>(cancellationToken: token);
            Assert.Contains("10.0.0.0/8", savedNetworks!.Networks);
            HealthTargetInput targetInput = new("https://example.test/health", 30, 5, 3, 2, false, "");
            using HttpResponseMessage createTarget = await client.PostAsJsonAsync("/internal/v1/health-admin/targets",
                new CreateHealthTargetCommand(new CreateHealthTargetInput(monitor.Id, null, targetInput), actor), token);
            createTarget.EnsureSuccessStatusCode();
            HealthTargetResult? healthTarget = await createTarget.Content.ReadFromJsonAsync<HealthTargetResult>(cancellationToken: token);
            Assert.AreEqual(HealthTargetStatus.Saved, healthTarget!.Status);
            HealthTargetSnapshot[]? healthTargets = await client.GetFromJsonAsync<HealthTargetSnapshot[]>($"/internal/v1/health-admin/targets?serviceId={monitor.Id:D}&page=1", token);
            Assert.AreEqual(healthTarget.Target!.Id, healthTargets!.Single().Id);
            InstancePolicySnapshot? instancePolicy = await client.GetFromJsonAsync<InstancePolicySnapshot>("/internal/v1/instance-admin/policy", token);
            Assert.IsNotNull(instancePolicy);
            using HttpResponseMessage savePolicy = await client.PutAsJsonAsync("/internal/v1/instance-admin/policy",
                new UpdateInstancePolicyCommand(new InstancePolicyInput(instancePolicy.PerService, instancePolicy.Total, instancePolicy.Version), actor), token);
            savePolicy.EnsureSuccessStatusCode();
            using HttpResponseMessage register = await client.PostAsJsonAsync("/internal/v1/collectors", new RegisterCollectorCommand("Collector", monitor.Id, true, actor), token);
            register.EnsureSuccessStatusCode();
            CollectorChangeResult? registered = await register.Content.ReadFromJsonAsync<CollectorChangeResult>(cancellationToken: token);
            Assert.AreEqual(CollectorChangeStatus.Updated, registered!.Status);
            using HttpResponseMessage targetIssue = await client.PostAsJsonAsync("/internal/v1/observation-sources", new IssueServiceSourceCommand("Target", actor), token);
            SourceCredentialIssue? target = await targetIssue.Content.ReadFromJsonAsync<SourceCredentialIssue>(cancellationToken: token);
            CollectorSummary? collector = await client.GetFromJsonAsync<CollectorSummary>($"/internal/v1/collectors/{registered.CollectorId:D}", token);
            Assert.IsNotNull(collector);
            using HttpResponseMessage addRoute = await client.PostAsJsonAsync($"/internal/v1/collectors/{collector.Id:D}/routes",
                new SetCollectorRouteCommand(target!.SourceId, collector.Version, "exporter", true, actor), token);
            Assert.AreEqual(CollectorChangeStatus.Updated, await addRoute.Content.ReadFromJsonAsync<CollectorChangeStatus>(cancellationToken: token));
            CollectorRouteSummary[]? routes = await client.GetFromJsonAsync<CollectorRouteSummary[]>($"/internal/v1/collectors/{collector.Id:D}/routes", token);
            Assert.AreEqual(target.SourceId, routes!.Single().SourceId);
            using HttpResponseMessage revoke = await client.PostAsJsonAsync($"/internal/v1/observation-sources/{source.Id:D}/revoke", new RevokeServiceSourceCommand(actor), token);
            Assert.AreEqual(HttpStatusCode.NoContent, revoke.StatusCode);
            Assert.IsNull(await auth.AuthenticateVersionedAsync(rotated.Credential, token));
        }, context.CancellationToken);

    private sealed class LogCount : IApplicationLogRetentionCounter
    {
        public Task<long> CountBeforeAsync(DateTimeOffset before, CancellationToken token) => Task.FromResult(23L);
    }

    private sealed class EmptyHostLogs : IHostLogRetention
    {
        public Task<long> CountAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset now, int days, CancellationToken token) => Task.FromResult(0L);
        public Task<int> DeleteBatchAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset now, int days, int batchSize, CancellationToken token) => Task.FromResult(0);
    }

    private sealed class RecordingAudit : IOperationAuditWriter<OperationAudit>
    {
        public Guid Actor { get; private set; }
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken)
        {
            Actor = audit.ActorId;
            return Task.CompletedTask;
        }
    }

    private static void RemoveWorkers(IServiceCollection services)
    {
        foreach (ServiceDescriptor? descriptor in services.Where(item => item.ServiceType == typeof(IHostedService) &&
            (item.ImplementationType?.Name is "HealthWorker" or "HealthPolicyWorker" or "HealthExpiryWorker" or "WorkDispatcher" ||
             item.ImplementationFactory?.Method.Name.Contains("AddHostedTemporalWorker", StringComparison.Ordinal) == true)).ToArray())
            services.Remove(descriptor);
    }
}
