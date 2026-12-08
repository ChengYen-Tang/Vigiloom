extern alias HostMonitoring;

using System.Net.Http.Json;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Data.SqlClient;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Operations.Retention;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using HostMonitoring::Vigiloom.HostMonitoring.Domain;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Operations.Application.Retention;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostRetentionIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task OperationsPolicyControlsHostAuditRetention() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDb, token) =>
        {
            DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(schedulingOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<HostMonitoringDbContext> hostOptions = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(hostDb.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            DbContextOptions<SchedulingDbContext> hostScheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(hostDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(hostScheduling)) await db.Database.MigrateAsync(token);
            await using (HostMonitoringDbContext db = new(hostOptions))
            {
                await db.Database.MigrateAsync(token);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                AgentSetting setting = new() { UpdatedBy = Guid.CreateVersion7(), UpdatedAt = now };
                db.Add(setting);
                db.Add(new AgentReplayPolicy());
                await db.SaveChangesAsync(token);
                foreach (int days in new[] { 40, 5 })
                    db.Add(new AgentSettingAudit { SettingId = setting.Id, ActorId = Guid.CreateVersion7(), OccurredAt = now.AddDays(-days),
                        EffectiveHeartbeatSeconds = 30, EffectiveSettingsPollSeconds = 300, EffectiveBatchIntervalSeconds = 60,
                        EffectiveRevision = "test", ChangeVersion = new byte[8] });
                await db.SaveChangesAsync(token);
            }
            SessionHandler? session = new();
            using WebApplicationFactory<HostMonitoring::Program> host = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Temporal:Enabled", "false");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:HostMonitoring"] = hostDb.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                    services.AddHttpClient<IdentityCookieValidator>().ConfigurePrimaryHttpMessageHandler(() => session);
                    services.AddSingleton<IOutboxHandler>(new AuditOutboxHandler());
                });
            });
            using HttpClient hostClient = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
            const string replayPath = "/api/v1/agent-management/replay-policy";
            using (HttpResponseMessage anonymous = await hostClient.GetAsync(replayPath, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            CookieAuthenticationOptions cookieOptions = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
            ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, session.AccountId.ToString("D")),
                new Claim("AspNet.Identity.SecurityStamp", "stamp")], IdentityConstants.ApplicationScheme);
            string cookie = cookieOptions.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(identity), IdentityConstants.ApplicationScheme));
            hostClient.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={cookie}");
            AgentReplayPolicyView? replay = await hostClient.GetFromJsonAsync<AgentReplayPolicyView>(replayPath, token);
            Assert.AreEqual(AgentReplayPhase.Disabled, replay!.Phase);
            AgentReplayPolicyUpdate change = new(AgentReplayPhase.Grace, replay.Version, true);
            using (HttpResponseMessage missingCsrf = await hostClient.PutAsJsonAsync(replayPath, change, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            const string metricPath = "/api/v1/settings/host-metrics/retention";
            HostMetricRetentionSnapshot? metricSettings = await hostClient.GetFromJsonAsync<HostMetricRetentionSnapshot>(metricPath, token);
            HostMetricRetentionPreviewRequest metricInput = new(10, 60, metricSettings!.Version);
            using (HttpResponseMessage missingCsrf = await hostClient.PostAsJsonAsync(metricPath + "/preview", metricInput, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            const string metricAdminPath = "/api/v1/agent-management/metric-settings/platform";
            AgentMetricSettingsView? metricAdmin = await hostClient.GetFromJsonAsync<AgentMetricSettingsView>(metricAdminPath, token);
            AgentMetricSettingsUpdate metricUpdate = new(new AgentMetricSettingsOverrides(45, null), metricAdmin!.Version);
            using (HttpResponseMessage missingCsrf = await hostClient.PutAsJsonAsync(metricAdminPath, metricUpdate, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            const string capacityPath = "/api/v1/agent-management/queue-capacity/platform";
            AgentQueueCapacityView? capacityBefore = await hostClient.GetFromJsonAsync<AgentQueueCapacityView>(capacityPath, token);
            AgentQueueCapacityUpdate capacityUpdate = new(new(1048576, 100), capacityBefore!.Version);
            using (HttpResponseMessage missingCsrf = await hostClient.PutAsJsonAsync(capacityPath, capacityUpdate, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
            DefaultHttpContext? antiContext = new() { RequestServices = host.Services, User = new ClaimsPrincipal(identity) };
            antiContext.Request.Scheme = "https";
            AntiforgeryTokenSet anti = host.Services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(antiContext);
            string antiCookie = antiContext.Response.Headers.SetCookie.Single()!.Split(';')[0];
            hostClient.DefaultRequestHeaders.Remove("Cookie");
            hostClient.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={cookie}; {antiCookie}");
            hostClient.DefaultRequestHeaders.Add("RequestVerificationToken", anti.RequestToken);
            using (HttpResponseMessage capacitySaved = await hostClient.PutAsJsonAsync(capacityPath, capacityUpdate, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, capacitySaved.StatusCode);
                Assert.AreEqual(100, (await capacitySaved.Content.ReadFromJsonAsync<AgentQueueCapacityView>(cancellationToken: token))!.Overrides.BatchCount);
            }
            using (HttpResponseMessage stale = await hostClient.PutAsJsonAsync(capacityPath, capacityUpdate, token)) Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            using (HttpResponseMessage invalid = await hostClient.PutAsJsonAsync(capacityPath, new AgentQueueCapacityUpdate(new(1, 100), ""), token)) Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (HttpResponseMessage metricUpdated = await hostClient.PutAsJsonAsync(metricAdminPath, metricUpdate, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, metricUpdated.StatusCode);
                Assert.AreEqual(45, (await metricUpdated.Content.ReadFromJsonAsync<AgentMetricSettingsView>(cancellationToken: token))!.Overrides.HostIntervalSeconds);
            }
            using (HttpResponseMessage stale = await hostClient.PutAsJsonAsync(metricAdminPath, metricUpdate, token)) Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            using (HttpResponseMessage metricPreviewResponse = await hostClient.PostAsJsonAsync(metricPath + "/preview", metricInput, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, metricPreviewResponse.StatusCode);
                HostMetricRetentionPreview? metricPreview = await metricPreviewResponse.Content.ReadFromJsonAsync<HostMetricRetentionPreview>(cancellationToken: token);
                using HttpResponseMessage metricSaved = await hostClient.PutAsJsonAsync(metricPath,
                    new HostMetricRetentionInput(10, 60, metricSettings.Version, metricPreview!.ConfirmationToken), token);
                Assert.AreEqual(HttpStatusCode.OK, metricSaved.StatusCode);
                Assert.AreEqual(10, (await metricSaved.Content.ReadFromJsonAsync<HostMetricRetentionSnapshot>(cancellationToken: token))!.RawDays);
            }
            using (HttpResponseMessage unconfirmed = await hostClient.PutAsJsonAsync(replayPath, change with { ConfirmedReceiversUpgraded = false }, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
            using (HttpResponseMessage saved = await hostClient.PutAsJsonAsync(replayPath, change, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
                Assert.AreEqual(AgentReplayPhase.Grace, (await saved.Content.ReadFromJsonAsync<AgentReplayPolicyView>(cancellationToken: token))!.Phase);
            }
            using (HttpResponseMessage stale = await hostClient.PutAsJsonAsync(replayPath, change, token)) Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            await using (HostMonitoringDbContext db = new(hostOptions))
                await db.Database.ExecuteSqlRawAsync("DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'); UPDATE [agent].[ReplayPolicies] SET [Phase] = 2, [FreshInstallation] = 1, [ActivatedAt] = @now, [GraceUntil] = NULL, [EnforcedAt] = @now WHERE [Scope] = 1", token);
            const string inboxPath = "/api/v1/settings/agent-inbox";
            AgentInboxSettingsSnapshot? inbox = await hostClient.GetFromJsonAsync<AgentInboxSettingsSnapshot>(inboxPath, token);
            Assert.IsFalse(inbox!.CleanupReady);
            using (HttpResponseMessage unconfirmed = await hostClient.PostAsJsonAsync(inboxPath + "/cutover", new AgentInboxCutoverRequest(inbox.Version, false), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
            using (HttpResponseMessage activated = await hostClient.PostAsJsonAsync(inboxPath + "/cutover", new AgentInboxCutoverRequest(inbox.Version, true), token))
                Assert.AreEqual(HttpStatusCode.NoContent, activated.StatusCode);
            using (HttpResponseMessage stale = await hostClient.PostAsJsonAsync(inboxPath + "/cutover", new AgentInboxCutoverRequest(inbox.Version, true), token))
                Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            session.Role = "Read only";
            using (HttpResponseMessage denied = await hostClient.GetAsync(replayPath, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage denied = await hostClient.GetAsync(metricPath, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage denied = await hostClient.GetAsync(metricAdminPath, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage denied = await hostClient.GetAsync(capacityPath, token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using WebApplicationFactory<Program> operations = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Testing");
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Services:HostMonitoring:Url", "http://host");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                    services.AddHttpClient<RemoteHostAuditRetention>().ConfigurePrimaryHttpMessageHandler(() => host.Server.CreateHandler());
                });
            });
            using HttpClient client = operations.CreateClient();
            AuditRetentionSnapshot? settings = await client.GetFromJsonAsync<AuditRetentionSnapshot>("/internal/v1/history/retention", token);
            Guid actor = Guid.CreateVersion7();
            using HttpResponseMessage previewResponse = await client.PostAsJsonAsync("/internal/v1/history/retention/preview", new RetentionPreviewChange(actor, new(30, settings!.Version)), token);
            previewResponse.EnsureSuccessStatusCode();
            AuditRetentionPreview? preview = await previewResponse.Content.ReadFromJsonAsync<AuditRetentionPreview>(cancellationToken: token);
            Assert.AreEqual(1L, preview!.AffectedRecords);
            using HttpResponseMessage updated = await client.PutAsJsonAsync("/internal/v1/history/retention", new RetentionChange(actor, new(30, settings.Version, preview.ConfirmationToken)), token);
            updated.EnsureSuccessStatusCode();
            await using (AsyncServiceScope scope = operations.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AuditRetentionCleanup>().RunAsync(token);
            await using HostMonitoringDbContext check = new(hostOptions);
            Assert.IsGreaterThan(DateTimeOffset.UtcNow.AddDays(-30), (await check.Set<AgentSettingAudit>().SingleAsync(token)).OccurredAt);
        }, outerToken), context.CancellationToken);

    private sealed class SessionHandler : HttpMessageHandler
    {
        public Guid AccountId { get; } = Guid.CreateVersion7();
        public string Role { get; set; } = "Administrator";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ValidatedCookieResponse([
                new(ClaimTypes.NameIdentifier, AccountId.ToString("D"), ClaimValueTypes.String, "LOCAL AUTHORITY", "LOCAL AUTHORITY"),
                new(ClaimTypes.Role, Role, ClaimValueTypes.String, "LOCAL AUTHORITY", "LOCAL AUTHORITY")
            ])) });
    }

    private sealed class AuditOutboxHandler : IOutboxHandler
    {
        public string MessageType => EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
