using System.Net;
using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[DoNotParallelize]
public sealed class DashboardHttpTests(TestContext context)
{
    [TestMethod]
    public Task DashboardEnforcesAuthorizationAndAuditsMutations() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (scheduleDb, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(identityDb.ConnectionString, token);
            GlobalConfiguration.Configuration.UseNoOpLogProvider();
            await HangfireSchemaInstaller.InstallAsync(scheduleDb.ConnectionString, token);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("ConnectionStrings:Vigiloom", scheduleDb.ConnectionString);
                builder.UseSetting("ConnectionStrings:Scheduling", scheduleDb.ConnectionString);
                builder.UseSetting("Hangfire:Enabled", "false");
            });
            await using (SchedulingDbContext db = await web.Services.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token))
                await db.Database.MigrateAsync(token);
            using HttpClient anonymous = PingTestSite.Client(web); using HttpClient reader = PingTestSite.Client(web); using HttpClient admin = PingTestSite.Client(web);
            using (HttpResponseMessage denied = await anonymous.GetAsync("/admin/jobs/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            await PingTestSite.LoginAsync(reader, "reader", token); await PingTestSite.LoginAsync(admin, "admin", token);
            using (HttpResponseMessage denied = await reader.GetAsync("/admin/jobs/", token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage page = await admin.GetAsync("/admin/jobs/", token))
            { Assert.AreEqual(HttpStatusCode.OK, page.StatusCode); Assert.IsTrue(page.Headers.CacheControl?.NoStore); }
            using (HttpResponseMessage get = await admin.GetAsync("/admin/jobs/jobs/failed/requeue", token)) Assert.AreEqual(HttpStatusCode.MethodNotAllowed, get.StatusCode);
            using (HttpResponseMessage forged = await admin.PostAsync("/admin/jobs/jobs/failed/requeue", new FormUrlEncodedContent(new Dictionary<string, string> { ["jobs[]"] = "1" }), token))
                Assert.AreEqual(HttpStatusCode.Forbidden, forged.StatusCode);
            using HttpResponseMessage csrf = await admin.GetAsync("/api/v1/session/antiforgery", token);
            using JsonDocument json = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync(token));
            string requestToken = json.RootElement.GetProperty("requestToken").GetString()!;
            using (HttpResponseMessage stats = await admin.PostAsync("/admin/jobs/stats", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = requestToken }), token))
                Assert.AreEqual(HttpStatusCode.OK, stats.StatusCode);
            IBackgroundJobClient jobs = web.Services.GetRequiredService<IBackgroundJobClient>();
            string job = jobs.Enqueue(() => Probe());
            using (HttpResponseMessage deleted = await admin.PostAsync("/admin/jobs/jobs/enqueued/delete", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["jobs[]"] = job, ["__RequestVerificationToken"] = requestToken }), token)) Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
            await using SqlConnection connection = new(scheduleDb.ConnectionString);
            await connection.OpenAsync(token);
            await using (SqlCommand query = connection.CreateCommand())
            {
                query.CommandText = "SELECT ActorId, Action, JobId, Result FROM scheduling.DashboardAudit WHERE JobId = @job";
                query.Parameters.AddWithValue("@job", job);
                await using SqlDataReader rows = await query.ExecuteReaderAsync(token);
                Assert.IsTrue(await rows.ReadAsync(token)); Assert.AreNotEqual(Guid.Empty, rows.GetGuid(0));
                Assert.AreEqual("/jobs/enqueued/delete", rows.GetString(1)); Assert.AreEqual(job, rows.GetString(2)); Assert.AreEqual("accepted", rows.GetString(3));
            }
            JobStorage storage = web.Services.GetRequiredService<JobStorage>();
            using (IStorageConnection check = storage.GetConnection()) Assert.AreEqual("Deleted", check.GetStateData(job)?.Name);
            new RecurringJobManager(storage).AddOrUpdate("dashboard-test", Job.FromExpression(() => Probe()), Cron.Daily(), new RecurringJobOptions());
            using (HttpResponseMessage trigger = await admin.PostAsync("/admin/jobs/recurring/trigger", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["jobs[]"] = "dashboard-test", ["__RequestVerificationToken"] = requestToken }), token)) Assert.AreEqual(HttpStatusCode.NoContent, trigger.StatusCode);
            Assert.IsGreaterThan(0L, storage.GetMonitoringApi().EnqueuedCount("default"));
            string blockedJob = jobs.Enqueue(() => Probe());
            await using (SqlCommand drop = connection.CreateCommand()) { drop.CommandText = "DROP TABLE scheduling.DashboardAudit"; await drop.ExecuteNonQueryAsync(token); }
            using (HttpResponseMessage blocked = await admin.PostAsync("/admin/jobs/jobs/enqueued/delete", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["jobs[]"] = blockedJob, ["__RequestVerificationToken"] = requestToken }), token)) Assert.AreEqual(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
            using IStorageConnection storageConnection = storage.GetConnection();
            Assert.AreEqual("Enqueued", storageConnection.GetStateData(blockedJob)?.Name);
        }, outer), context.CancellationToken);

    public static void Probe() { }
}
