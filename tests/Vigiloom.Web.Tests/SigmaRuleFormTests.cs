using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Devices;
using Vigiloom.Web.HostMonitoring;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SigmaRuleFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorSelectsSamplesTestsAndAppliesRule() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var device = Guid.CreateVersion7(); var other = Guid.CreateVersion7(); var logs = new Logs(); var rules = new Rules();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Security:Url", "http://security"); builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new Devices(device, other));
                services.RemoveAll<IHostLogHistory>(); services.AddSingleton<IHostLogHistory>(logs);
                services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => rules);
            });
        });
        using var admin = PingTestSite.Client(web); using var reader = PingTestSite.Client(web);
        await PingTestSite.LoginAsync(admin, "admin", token); await PingTestSite.LoginAsync(reader, "reader", token);
        var path = $"/settings/sigma/rule?path=rules%2Ftest.yml&device={device:D}";
        using (var denied = await reader.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
        using var page = await admin.GetAsync(path, token);
        var first = await Fields(page, "sigma-rule-test", token);
        var firstId = first["TestInput.Samples[0].MessageId"];
        first["TestInput.Samples[0].Expected"] = "Match"; first["TestInput.Action"] = "next";
        using var next = await admin.PostAsync(path, new FormUrlEncodedContent(first), token);
        var second = await Fields(next, "sigma-rule-test", token);
        Assert.AreEqual(firstId, second["TestInput.Selected[0].MessageId"]);
        Assert.AreNotEqual(firstId, second["TestInput.Samples[0].MessageId"]);
        second["TestInput.Samples[0].Expected"] = "NoMatch"; second["TestInput.NextDevice"] = other.ToString("D"); second["TestInput.Action"] = "switch";
        using var switched = await admin.PostAsync(path, new FormUrlEncodedContent(second), token);
        var selected = await Fields(switched, "sigma-rule-test", token);
        Assert.AreEqual(firstId, selected["TestInput.Selected[0].MessageId"]); Assert.IsTrue(selected.ContainsKey("TestInput.Selected[1].MessageId"));
        Assert.AreEqual(other.ToString("D"), selected["TestInput.DeviceId"]);
        selected["TestInput.RangeHours"] = "168"; selected["TestInput.Action"] = "range";
        using var range = await admin.PostAsync(path, new FormUrlEncodedContent(selected), token);
        var runFields = await Fields(range, "sigma-rule-test", token);
        Assert.AreEqual(firstId, runFields["TestInput.Selected[0].MessageId"]); Assert.IsTrue(runFields.ContainsKey("TestInput.Selected[1].MessageId"));
        runFields["TestInput.Action"] = "run"; runFields["TestInput.RangeHours"] = "168";
        var expected = runFields["TestInput.Selected[0].Expected"]; runFields["TestInput.Selected[0].Expected"] = "NoMatch";
        using (var failed = await admin.PostAsync(path, new FormUrlEncodedContent(runFields), token))
        {
            var text = WebUtility.HtmlDecode(await failed.Content.ReadAsStringAsync(token));
            Assert.Contains("試跑未通過", text); Assert.Contains("預期 不應命中，實際 應命中", text);
        }
        runFields["TestInput.Selected[0].Expected"] = expected;
        using var passed = await admin.PostAsync(path, new FormUrlEncodedContent(runFields), token);
        var state = await Fields(passed, "sigma-rule-state", token);
        using (var enabled = await admin.PostAsync(path, new FormUrlEncodedContent(state), token))
            Assert.Contains("規則已啟用", WebUtility.HtmlDecode(await enabled.Content.ReadAsStringAsync(token)));
        runFields["TestInput.Exceptions"] = "EventID=0";
        using var adjusted = await admin.PostAsync(path, new FormUrlEncodedContent(runFields), token);
        var adjustedText = WebUtility.HtmlDecode(await adjusted.Content.ReadAsStringAsync(token));
        Assert.Contains("目前生效的排除條件", adjustedText); Assert.Contains("無。", adjustedText);
        Assert.Contains("套用通過的試跑", adjustedText);
        var apply = await Fields(adjusted, "sigma-rule-state", token); apply["StateInput.Apply"] = "true";
        using (var applied = await admin.PostAsync(path, new FormUrlEncodedContent(apply), token))
            Assert.Contains("EventID = 0", WebUtility.HtmlDecode(await applied.Content.ReadAsStringAsync(token)));
        Assert.IsTrue(rules.Applied);
    }, context.CancellationToken);

    private static async Task<Dictionary<string, string>> Fields(HttpResponseMessage response, string name, CancellationToken token)
    {
        response.EnsureSuccessStatusCode(); var document = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
        var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);
        return form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
    }
    private sealed class Devices(Guid device, Guid other) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            return Json(new DevicePage([new(device, "Host", "host", [], true, true, false, now, now, "v1"), new(other, "Other", "other", [], true, true, false, now, now, "v1")], 1, 50, 2));
        }
    }
    private sealed class Logs : IHostLogHistory
    {
        private readonly Guid agent = Guid.CreateVersion7(), first = Guid.CreateVersion7(), second = Guid.CreateVersion7();
        public Task<HostLogPage?> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, Guid? sourceId, CancellationToken token, HostLogFilter? filter = null)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult<HostLogPage?>(new([new(agent, cursor is null ? first : second, Guid.CreateVersion7(), AgentLogSourceKind.TextFile,
                "log", 1, now, now, cursor is null ? "first" : "second", null, null, null, null, null, null)], cursor is null ? "next" : null));
        }
    }
    private sealed class Rules : HttpMessageHandler
    {
        private readonly Guid source = Guid.CreateVersion7(), revision = Guid.CreateVersion7();
        private Guid? latest, active; private bool passed, enabled; private IReadOnlyList<SigmaRuleException>? exceptions, activeExceptions;
        public bool Applied { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                var rule = new SigmaSourceRule("rules/test.yml", "Test rule", null, "author", "license", "https://example.test/license", "https://example.test/rule", new string('a', 64));
                return await Json(new SigmaDetectionRulePage(new(SigmaAvailability.Ready, source, revision, "v1", "commit", new string('b', 64), 1, 0),
                    [new(rule, true, null, latest, latest is null ? null : passed, enabled, enabled, "v1", exceptions, active, activeExceptions)], null));
            }
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.AreNotEqual(Guid.Empty, body.GetProperty("actorId").GetGuid());
            if (request.Method == HttpMethod.Post)
            {
                var input = body.GetProperty("input").Deserialize<SigmaRuleTestRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Assert.HasCount(2, input.Samples);
                var observations = input.Samples.Select((sample, i) => new SigmaRuleTestObservation(sample.AgentId, sample.MessageId, sample.Expected, i == 0 ? SigmaExpectedOutcome.Match : SigmaExpectedOutcome.NoMatch)).ToArray();
                passed = observations.All(x => x.Actual == x.Expected); latest = Guid.CreateVersion7(); exceptions = input.Exceptions;
                return await Json(new { Status = SigmaRuleTestStatus.Saved, Result = new SigmaRuleTestResponse(latest.Value, passed, observations) });
            }
            var state = body.GetProperty("input").Deserialize<SigmaRuleStateRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.AreEqual(source, state.SourceId); Assert.AreEqual(latest, state.TestId); Assert.IsTrue(state.Enabled);
            enabled = true; active = latest; activeExceptions = exceptions; Applied = activeExceptions?.Count > 0;
            return await Json(SigmaRuleChangeStatus.Changed);
        }
    }
    private static Task<HttpResponseMessage> Json<T>(T value) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
}
