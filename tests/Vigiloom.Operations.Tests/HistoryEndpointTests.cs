using System.Net;
using System.Net.Http.Json;
using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[DoNotParallelize]
public sealed class HistoryEndpointTests(TestContext context)
{
    [TestMethod]
    public Task HistoryCanBeQueriedAndRetentionKeepsOpenAlerts() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            GlobalConfiguration.Configuration.UseNoOpLogProvider();
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            services.AddModuleSqlServer<CentralLogsDbContext>(database.ConnectionString, "logs", migrationHistory: "__EFMigrationsHistory_CentralLogs");
            using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OperationsDbContext> factory = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (CentralLogsDbContext db = await provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await HangfireSchemaInstaller.InstallAsync(database.ConnectionString, token);
            DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-400);
            PingAlert open = new() { DeviceId = Guid.CreateVersion7(), Target = "open.example", OpenedAt = old };
            PingAlert closed = new() { DeviceId = Guid.CreateVersion7(), Target = "closed.example", OpenedAt = old, RecoveredAt = old };
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token))
            {
                db.Set<PingAlert>().AddRange(open, closed);
                db.Set<Notification>().Add(new Notification { MessageId = Guid.CreateVersion7(), Source = "ping", Title = "Old alert", Detail = "Details", OccurredAt = old });
                await db.SaveChangesAsync(token);
            }
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.UseEnvironment("Testing");
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }));
                web.ConfigureTestServices(s =>
                {
                    foreach (string? name in new[] { "WorkDispatcher", "LineAggregationWorker" })
                    {
                        ServiceDescriptor? worker = s.SingleOrDefault(item => item.ImplementationType?.Name == name);
                        if (worker is not null) s.Remove(worker);
                    }
                    s.RemoveAll<IDataProtectionProvider>();
                    s.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                });
            });
            using HttpClient client = host.CreateClient();
            using (HttpResponseMessage live = await client.GetAsync("/health/live", token)) Assert.AreEqual(HttpStatusCode.OK, live.StatusCode);
            using (HttpResponseMessage ready = await client.GetAsync("/health/ready", token)) Assert.AreEqual(HttpStatusCode.OK, ready.StatusCode);
            WorkOverview? jobs = await client.GetFromJsonAsync<WorkOverview>("/internal/v1/diagnostics/jobs", token);
            Assert.IsNotNull(jobs);
            Assert.AreEqual(0, jobs.FailedMessages);
            AlertEpisodePage? alerts = await client.GetFromJsonAsync<AlertEpisodePage>("/internal/v1/history/alerts", token);
            Assert.HasCount(2, alerts!.Items);
            NotificationPage? notices = await client.GetFromJsonAsync<NotificationPage>("/internal/v1/history/notifications?source=ping", token);
            Assert.AreEqual("Old alert", notices!.Items.Single().Title);
            using (HttpResponseMessage invalid = await client.GetAsync("/internal/v1/history/alerts?start=2026-02-01&end=2026-01-01", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            AuditRetentionSnapshot? settings = await client.GetFromJsonAsync<AuditRetentionSnapshot>("/internal/v1/history/retention", token);
            Assert.IsNotNull(settings);
            Guid actor = Guid.CreateVersion7();
            using HttpResponseMessage previewResponse = await client.PostAsJsonAsync("/internal/v1/history/retention/preview",
                new RetentionPreviewChange(actor, new(30, settings.Version)), token);
            AuditRetentionPreview? preview = await previewResponse.Content.ReadFromJsonAsync<AuditRetentionPreview>(token);
            Assert.IsNotNull(preview);
            Assert.AreEqual(1, preview.AlertEpisodes);
            Assert.AreEqual(1, preview.Notifications);
            using HttpResponseMessage update = await client.PutAsJsonAsync("/internal/v1/history/retention",
                new RetentionChange(actor, new(30, settings.Version, preview.ConfirmationToken)), token);
            Assert.AreEqual(HttpStatusCode.OK, update.StatusCode);
            string from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"));
            string to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));
            OperationAuditPage? audit = await client.GetFromJsonAsync<OperationAuditPage>($"/internal/v1/audit/audit-retention?from={from}&to={to}", token);
            Assert.AreEqual(actor, audit!.Items.Single().ActorId);
            Assert.AreEqual(30, audit.Items.Single().AuditRetention?.CurrentDays);
            using (HttpResponseMessage missing = await client.GetAsync($"/internal/v1/audit/missing?from={from}&to={to}", token))
                Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            // Run a regular scheduler against the shared storage; the Operations worker only consumes its queue.
            await using (OperationsDbContext schedulingDb = await factory.CreateDbContextAsync(token))
            {
                string previous = DateTime.UtcNow.AddHours(-2).ToString("O");
                await schedulingDb.Database.ExecuteSqlAsync($"""
                    IF EXISTS (SELECT 1 FROM [hangfire].[Hash] WHERE [Key] = 'recurring-job:vigiloom-operations-retention' AND [Field] = 'LastExecution')
                        UPDATE [hangfire].[Hash] SET [Value] = {previous} WHERE [Key] = 'recurring-job:vigiloom-operations-retention' AND [Field] = 'LastExecution';
                    ELSE
                        INSERT INTO [hangfire].[Hash] ([Key], [Field], [Value]) VALUES ('recurring-job:vigiloom-operations-retention', 'LastExecution', {previous});
                    UPDATE [hangfire].[Set] SET Score = 0 WHERE [Key] = 'recurring-jobs' AND Value = 'vigiloom-operations-retention';
                    """, token);
            }
            GlobalConfiguration.Configuration.UseNoOpLogProvider();
            using BackgroundJobServer scheduler = new(new BackgroundJobServerOptions
            { Queues = ["scheduler"], SchedulePollingInterval = TimeSpan.FromSeconds(1) }, host.Services.GetRequiredService<JobStorage>());
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(45);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using OperationsDbContext check = await factory.CreateDbContextAsync(token);
                if (!await check.Set<Notification>().AnyAsync(token)) break;
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
            await using OperationsDbContext result = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(open.Id, (await result.Set<PingAlert>().SingleAsync(token)).Id);
            Assert.AreEqual(0, await result.Set<Notification>().CountAsync(token));
            await VerifyAlertTrendAsync(client, result, token);
        }, context.CancellationToken);

    private static async Task VerifyAlertTrendAsync(HttpClient client, OperationsDbContext db, CancellationToken token)
    {
        DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(-1).ToOffset(TimeSpan.FromHours(8));
        DateTimeOffset end = start.AddMinutes(1);
        Guid device = Guid.CreateVersion7();
        Guid service = Guid.CreateVersion7();
        for (int i = -1; i <= 60; i++)
        {
            DateTimeOffset time = start.AddSeconds(i);
            db.Set<PingAlert>().Add(new PingAlert { DeviceId = device, Target = "test.example", OpenedAt = time, RecoveredAt = time });
        }
        db.Set<ServiceHealthAlert>().Add(new ServiceHealthAlert
        {
            ServiceId = service, TargetId = Guid.CreateVersion7(), OpenedAt = start.AddSeconds(59), State = 1
        });
        await db.SaveChangesAsync(token);
        RemoteNotificationReader reader = new(client);
        AlertTrendPoint[] points = await reader.GetTrendAsync(start, end, token);
        Assert.HasCount(61, points);
        Assert.AreEqual(new AlertTrendPoint(device, true, start.AddSeconds(59)), points[0]);
        Assert.AreEqual(new AlertTrendPoint(service, false, start.AddSeconds(59)), points[1]);
        Assert.AreEqual(new AlertTrendPoint(device, true, start), points[^1]);
        using HttpResponseMessage invalid = await client.GetAsync("/internal/v1/history/alert-trend?start=2026-01-01&end=2026-03-01", token);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}
