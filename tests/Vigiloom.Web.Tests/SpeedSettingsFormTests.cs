using System.Net;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SpeedSettingsFormTests(TestContext context)
{
    [TestMethod]
    public Task ScheduleAndRetentionFormsKeepIndependentVersions() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var schedule = new Schedule(); var retention = new Retention(schedule);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ISpeedSettings>(); services.AddSingleton<ISpeedSettings>(schedule);
                    services.RemoveAll<ISpeedRetentionSettings>(); services.AddSingleton<ISpeedRetentionSettings>(retention);
                });
            });
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/speed-tests";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using (var page = await admin.GetAsync(path, token))
            {
                var html = await page.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain("開始測速", WebUtility.HtmlDecode(html));
                var fields = await Fields(html, "speed-settings", token);
                fields["Input.Automatic"] = "false"; fields["Input.Hours"] = "6";
                fields["Input.MaxMiB"] = "200"; fields["Input.Timeout"] = "45";
                using var saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
                Assert.IsFalse(schedule.Current.Automatic);
                Assert.AreEqual("schedule-2", schedule.Current.Version);
                using var stale = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.Contains("設定已被其他操作變更", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync(token)));
            }
            Dictionary<string, string> confirmation;
            using (var page = await admin.GetAsync(path, token))
            {
                var fields = await Fields(await page.Content.ReadAsStringAsync(token), "speed-retention", token);
                fields["Input.Days"] = "30";
                using var preview = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
                confirmation = await Fields(await preview.Content.ReadAsStringAsync(token), "speed-retention", token);
                Assert.AreEqual("confirm", confirmation["Input.ConfirmationToken"]);
                Assert.AreEqual(365, retention.Current.Days);
            }
            retention.FailScheduleRefresh = true;
            using (var saved = await admin.PostAsync(path, new FormUrlEncodedContent(confirmation), token))
            {
                var html = WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync(token));
                Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode);
                Assert.AreEqual(30, retention.Current.Days);
                Assert.Contains("保存設定已儲存", html);
                Assert.Contains("保存期限已儲存，但無法更新測速排程設定", html);
            }
        }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> Fields(string html, string name, CancellationToken token)
    {
        var document = await new HtmlParser().ParseDocumentAsync(html, token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class Schedule : ISpeedSettings
    {
        public bool FailRead { get; set; }
        public SpeedSettingsSnapshot Current { get; private set; } = new(true, 6, 200, 45, "schedule-1", null, 0);
        public Task<SpeedSettingsSnapshot> GetAsync(CancellationToken token) => FailRead ? throw new HttpRequestException("Unavailable") : Task.FromResult(Current);
        public Task<SpeedSettingsSnapshot?> UpdateAsync(SpeedSettingsInput input, Guid actor, CancellationToken token)
        {
            if (input.Version != Current.Version) return Task.FromResult<SpeedSettingsSnapshot?>(null);
            Current = Current with { Automatic = input.Automatic, IntervalHours = input.IntervalHours, MaxMiB = input.MaxMiB,
                TimeoutSeconds = input.TimeoutSeconds, Version = "schedule-2" };
            return Task.FromResult<SpeedSettingsSnapshot?>(Current);
        }
    }
    private sealed class Retention(Schedule schedule) : ISpeedRetentionSettings
    {
        public bool FailScheduleRefresh { get; set; }
        public SpeedRetentionSnapshot Current { get; private set; } = new(365, "retention-1", 0, 0, null);
        public Task<SpeedRetentionSnapshot> GetAsync(CancellationToken token) => Task.FromResult(Current);
        public Task<SpeedRetentionPreview?> PreviewAsync(int days, string version, Guid actor, CancellationToken token) =>
            Task.FromResult<SpeedRetentionPreview?>(new(days, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(-days), 3, version, "confirm"));
        public Task<SpeedRetentionSnapshot?> UpdateAsync(SpeedRetentionInput input, Guid actor, CancellationToken token)
        {
            Assert.AreEqual("retention-1", input.Version);
            Assert.AreEqual("confirm", input.ConfirmationToken);
            Current = Current with { Days = input.Days, Version = "retention-2" };
            schedule.FailRead = FailScheduleRefresh;
            return Task.FromResult<SpeedRetentionSnapshot?>(Current);
        }
    }
}
