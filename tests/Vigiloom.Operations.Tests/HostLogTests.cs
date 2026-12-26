using System.Net;
using System.Net.Http.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;
using OtlpLog = OpenTelemetry.Proto.Logs.V1.LogRecord;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostLogTests(TestContext context)
{
    [TestMethod]
    public Task HostAndApplicationLogsAreStoredAndHostReplayIsDeduplicated() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<CentralLogsDbContext>(database.ConnectionString, "logs", migrationHistory: "__EFMigrationsHistory_CentralLogs");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            await using (OperationsDbContext db = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (CentralLogsDbContext db = await provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                });
            });
            using HttpClient client = host.CreateClient();
            AgentLogRecord item = new(Guid.CreateVersion7(), DateTimeOffset.UtcNow, "login", null, null, null, null, null);
            AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), DateTimeOffset.UtcNow,
                Guid.CreateVersion7(), AgentLogSourceKind.TextFile, "auth", 1, [item]);
            HostLogSubmission input = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 0, batch);
            using (HttpResponseMessage first = await client.PostAsJsonAsync("/internal/v1/host-logs", input, token)) Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            using (HttpResponseMessage identities = await client.PostAsJsonAsync("/internal/v1/host-logs/identities",
                new HostLogReadRequest(input.AgentId, [item.MessageId, Guid.CreateVersion7()]), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, identities.StatusCode);
                Assert.AreSequenceEqual(new[] { item.MessageId }, (await identities.Content.ReadFromJsonAsync<Guid[]>(cancellationToken: token))!, SequenceOrder.InAnyOrder);
            }
            using (HttpResponseMessage read = await client.PostAsJsonAsync("/internal/v1/host-logs/read", new HostLogReadRequest(input.AgentId, [item.MessageId]), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
                HostLogEntry[]? records = await read.Content.ReadFromJsonAsync<HostLogEntry[]>(cancellationToken: token);
                Assert.HasCount(1, records!);
                Assert.AreEqual("login", records![0].Content);
                Assert.AreEqual(item.MessageId, records[0].MessageId);
            }
            using (HttpResponseMessage other = await client.PostAsJsonAsync("/internal/v1/host-logs/read", new HostLogReadRequest(Guid.CreateVersion7(), [item.MessageId]), token))
                Assert.IsEmpty((await other.Content.ReadFromJsonAsync<HostLogEntry[]>(cancellationToken: token))!);
            using (HttpResponseMessage invalid = await client.PostAsJsonAsync("/internal/v1/host-logs/read", new HostLogReadRequest(Guid.Empty, [item.MessageId]), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            using (HttpResponseMessage repeated = await client.PostAsJsonAsync("/internal/v1/host-logs", input, token)) Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
            using (HttpResponseMessage conflicting = await client.PostAsJsonAsync("/internal/v1/host-logs", input with { Batch = batch with { Items = [item with { Content = "changed" }] } }, token))
                Assert.AreEqual(HttpStatusCode.Conflict, conflicting.StatusCode);
            byte[] payload = new OtlpLog { Body = new AnyValue { StringValue = "Application event" } }.ToByteArray();
            byte[] traceId = Enumerable.Repeat((byte)1, 16).ToArray();
            ApplicationLogSubmission appLog = new(Guid.CreateVersion7(), Guid.CreateVersion7(), null,
                [1], [], "", "", [new ApplicationLogItem(DateTimeOffset.UtcNow, false, false, traceId, null, payload)]);
            using (HttpResponseMessage application = await client.PostAsJsonAsync("/internal/v1/application-logs", appLog, token))
                Assert.AreEqual(HttpStatusCode.OK, application.StatusCode);
            ApplicationLogScope appScope = new(appLog.ServiceId, null, appLog.ScopePayload, "", appLog.Items);
            ApplicationLogBatch grouped = new(appLog.SourceId, [new ApplicationLogResource(new byte[60_000], "", [appScope, appScope])]);
            using (HttpResponseMessage duplicateApplication = await client.PostAsJsonAsync("/internal/v1/application-logs/grouped", grouped, token))
                Assert.AreEqual(HttpStatusCode.OK, duplicateApplication.StatusCode);
            using (HttpResponseMessage invalidBatch = await client.PostAsJsonAsync("/internal/v1/application-logs/batch",
                new[] { appLog, appLog with { SourceId = Guid.CreateVersion7() } }, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidBatch.StatusCode);
            await using CentralLogsDbContext logs = await provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await logs.HostLogs.CountAsync(token));
            Assert.AreEqual(3, await logs.LogRecords.CountAsync(token));
            Assert.AreEqual(1, await logs.HostLogSecurityReferences.CountAsync(token));
            Assert.AreEqual(1, await logs.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            System.Text.Json.JsonElement latest = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/internal/v1/application-logs/{appLog.ServiceId:D}/latest", token);
            Assert.IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-1), latest.GetProperty("lastReceivedAt").GetDateTimeOffset());
            using HttpResponseMessage latestBatch = await client.PostAsJsonAsync("/internal/v1/application-logs/latest-by-service", new[] { appLog.ServiceId, Guid.CreateVersion7() }, token);
            latestBatch.EnsureSuccessStatusCode();
            ApplicationLogLastReceived[]? lastTimes = await latestBatch.Content.ReadFromJsonAsync<ApplicationLogLastReceived[]>(cancellationToken: token);
            Assert.IsNotNull(lastTimes);
            Assert.AreEqual(appLog.ServiceId, lastTimes.Single().ServiceId);
            Assert.IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-1), lastTimes[0].ReceivedAt);
            await using OperationsDbContext timeline = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await timeline.Set<TimelineRecord>().CountAsync(x => x.Source == "host-log" && x.ResourceId == input.DeviceId, token));
            Assert.AreEqual("", (await timeline.Set<TimelineRecord>().AsNoTracking().SingleAsync(x => x.Source == "host-log", token)).Evidence);
            IDbContextFactory<CentralLogsDbContext> logContexts = provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>();
            await HostLogBackfill.ConvertTimelineAsync(logContexts, true, token);
            Assert.Contains("login", (await timeline.Set<TimelineRecord>().AsNoTracking().SingleAsync(x => x.Source == "host-log", token)).Evidence);
            await HostLogBackfill.ConvertTimelineAsync(logContexts, false, token);
            Assert.AreEqual("", (await timeline.Set<TimelineRecord>().AsNoTracking().SingleAsync(x => x.Source == "host-log", token)).Link);
            Assert.AreEqual(3, await timeline.Set<TimelineRecord>().CountAsync(x => x.Source == "service-log" && x.ResourceId == appLog.ServiceId, token));
            string from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"));
            string until = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));
            HostLogPage? hostHistory = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}", token);
            HostLogEvidenceView? evidence = await client.GetFromJsonAsync<HostLogEvidenceView>($"/internal/v1/host-logs/{input.DeviceId:D}/{input.AgentId:D}/{item.MessageId:D}", token);
            Assert.AreEqual(item.Content, evidence!.Content);
            using (HttpResponseMessage wrongDevice = await client.GetAsync($"/internal/v1/host-logs/{Guid.CreateVersion7():D}/{input.AgentId:D}/{item.MessageId:D}", token))
                Assert.AreEqual(HttpStatusCode.NotFound, wrongDevice.StatusCode);
            Assert.HasCount(1, hostHistory!.Items);
            Assert.AreEqual(item.MessageId, hostHistory.Items[0].MessageId);
            HostLogPage? otherHost = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{Guid.CreateVersion7():D}?from={from}&until={until}", token);
            Assert.IsEmpty(otherHost!.Items);
            HostLogPage? wrongSource = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&sourceId={Guid.CreateVersion7():D}", token);
            Assert.IsEmpty(wrongSource!.Items);
            using (HttpResponseMessage badCursor = await client.GetAsync($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&cursor=invalid", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, badCursor.StatusCode);
            TelemetryPage<TelemetryLog, TelemetryContext>? history = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}", token);
            Assert.HasCount(3, history!.Items);
            Assert.HasCount(3, history.Contexts);
            Assert.AreSequenceEqual(payload, history.Items[0].Record);
            TelemetryPage<TelemetryLog, TelemetryContext>? filtered = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=1&traceId={Convert.ToHexString(traceId)}", token);
            Assert.HasCount(3, filtered!.Items);
            TelemetryPage<TelemetryLog, TelemetryContext>? absent = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=1&traceId={new string('2', 32)}", token);
            Assert.IsEmpty(absent!.Items);
            TelemetryPage<TelemetryLog, TelemetryContext>? otherHistory = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{Guid.CreateVersion7():D}?from={from}&to={until}&page=1", token);
            Assert.IsEmpty(otherHistory!.Items);
            using (HttpResponseMessage invalidTrace = await client.GetAsync($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=1&traceId=abc", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidTrace.StatusCode);
            EventTimelinePage? hostEvents = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}&source=host-log", token);
            Assert.Contains("login", hostEvents!.Items.Single().Evidence);
            Assert.AreEqual($"/devices/{input.DeviceId:D}/host-logs/{input.AgentId:D}/{item.MessageId:D}", hostEvents.Items.Single().Link);
            EventTimelinePage? events = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}&source=service-log", token);
            Assert.HasCount(3, events!.Items);
            Assert.IsTrue(events.Items.All(entry => entry.Summary.Contains("Application event", StringComparison.Ordinal)));
            Domain.Logs.LogRecord existingLog = await logs.LogRecords.FirstAsync(token);
            for (int i = 0; i < 25; i++)
                logs.LogRecords.Add(new Vigiloom.Operations.Domain.Logs.LogRecord
                {
                    ServiceId = appLog.ServiceId, ContextId = existingLog.ContextId, OccurredAt = existingLog.OccurredAt,
                    ReceivedAt = existingLog.ReceivedAt, RecordPayload = payload
                });
            await logs.SaveChangesAsync(token);
            TelemetryPage<TelemetryLog, TelemetryContext>? firstPage = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}", token);
            TelemetryPage<TelemetryLog, TelemetryContext>? secondPage = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=2", token);
            Assert.HasCount(25, firstPage!.Items);
            Assert.IsTrue(firstPage.HasMore);
            Assert.HasCount(3, secondPage!.Items);
            Assert.IsFalse(secondPage.HasMore);
            AgentLogRecord[] moreItems = Enumerable.Range(0, 26).Select(i => item with { MessageId = Guid.CreateVersion7(), Content = $"event {i}" }).ToArray();
            using (HttpResponseMessage more = await client.PostAsJsonAsync("/internal/v1/host-logs", input with { Batch = batch with { BatchId = Guid.CreateVersion7(), Items = moreItems } }, token))
                Assert.AreEqual(HttpStatusCode.OK, more.StatusCode);
            HostLogPage? hostFirst = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}", token);
            Assert.HasCount(25, hostFirst!.Items);
            Assert.IsNotNull(hostFirst.NextCursor);
            HostLogPage? hostSecond = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&cursor={Uri.EscapeDataString(hostFirst.NextCursor)}", token);
            Assert.HasCount(2, hostSecond!.Items);
            Assert.IsNull(hostSecond.NextCursor);
            Assert.HasCount(27, hostFirst.Items.Concat(hostSecond.Items).Select(x => x.MessageId).Distinct());
            string hostUrl = $"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&facets=true";
            HostLogPage? jumped = await client.GetFromJsonAsync<HostLogPage>($"{hostUrl}&page=2", token);
            Assert.AreSequenceEqual(hostSecond.Items.Select(x => x.MessageId), jumped!.Items.Select(x => x.MessageId));
            Assert.AreEqual(27L, jumped.Facets!.Levels.Sum(level => level.Count));
            using (HttpResponseMessage invalidPage = await client.GetAsync($"{hostUrl}&page=0", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidPage.StatusCode);
            DateTimeOffset oldTime = DateTimeOffset.UtcNow.AddDays(-30);
            Domain.Logs.LogContext oldContext = new() { ServiceId = appLog.ServiceId, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
            logs.LogRecords.Add(new Vigiloom.Operations.Domain.Logs.LogRecord
            { ServiceId = appLog.ServiceId, Context = oldContext, OccurredAt = oldTime, ReceivedAt = oldTime, RecordPayload = payload });
            await logs.SaveChangesAsync(token);
            using (HttpResponseMessage invalidRetention = await client.PostAsJsonAsync("/internal/v1/application-logs/cleanup", new ApplicationLogCleanupRequest(0), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidRetention.StatusCode);
            using (HttpResponseMessage cleanup = await client.PostAsJsonAsync("/internal/v1/application-logs/cleanup", new ApplicationLogCleanupRequest(14), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, cleanup.StatusCode);
                ApplicationLogCleanupResult? result = await cleanup.Content.ReadFromJsonAsync<ApplicationLogCleanupResult>(cancellationToken: token);
                Assert.AreEqual(1, result!.Logs);
                Assert.AreEqual(1, result.Contexts);
                Assert.IsFalse(result.HasMore);
            }
            Assert.AreEqual(28, await logs.LogRecords.CountAsync(token));
            Assert.AreEqual(3, await logs.LogContexts.CountAsync(token));
            // Cross a delete batch boundary, leaving live summaries of both sources untouched.
            for (int i = 1; i <= 501; i++)
                timeline.Set<TimelineRecord>().Add(new TimelineRecord
                {
                    MessageId = Guid.CreateVersion7(), LocalLogRowId = long.MaxValue - i,
                    Source = i % 2 == 0 ? "host-log" : "service-log", Time = DateTimeOffset.UtcNow,
                    ResourceId = input.DeviceId, ResourceKind = "device", Summary = "expired", Evidence = "", Link = "/devices"
                });
            await timeline.SaveChangesAsync(token);
            timeline.ChangeTracker.Clear();
            await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
            {
                TimelineLogCleanup cleanup = scope.ServiceProvider.GetRequiredService<TimelineLogCleanup>();
                Assert.AreEqual(501L, await cleanup.RunAsync(token));
                Assert.AreEqual(0L, await cleanup.RunAsync(token));
            }
            await logs.LogRecords.ExecuteDeleteAsync(token);
            await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                Assert.AreEqual(3L, await scope.ServiceProvider.GetRequiredService<TimelineLogCleanup>().RunAsync(token));
            Assert.AreEqual(27, await timeline.Set<TimelineRecord>().CountAsync(token));
            await using SchedulingDbContext scheduling = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(2, await scheduling.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            ApplicationLogBatch sharedResource = new(appLog.SourceId,
                [new ApplicationLogResource(new byte[60_000], "", Enumerable.Repeat(appScope, 72).ToArray())]);
            using HttpResponseMessage shared = await client.PostAsJsonAsync("/internal/v1/application-logs/grouped", sharedResource, token);
            Assert.AreEqual(HttpStatusCode.OK, shared.StatusCode);
            Assert.AreEqual(72, await logs.LogRecords.CountAsync(token));
            AgentLogRecord multiline = item with { MessageId = Guid.CreateVersion7(), Content = "start\n  continuation 狀態🚀\n" };
            AgentLogRecord gap = item with { MessageId = Guid.CreateVersion7(), Content = "", Gap = new AgentLogGap(AgentLogGapReason.InvalidEncoding, 1) };
            using (HttpResponseMessage structured = await client.PostAsJsonAsync("/internal/v1/host-logs",
                input with { Batch = batch with { BatchId = Guid.CreateVersion7(), Items = [multiline, gap] } }, token))
                Assert.AreEqual(HttpStatusCode.OK, structured.StatusCode);
            Guid[] deliveries = await logs.HostLogSecurityReferences
                .Where(x => x.AgentId == input.AgentId && (x.MessageId == multiline.MessageId || x.MessageId == gap.MessageId))
                .Select(x => x.DeliveryId).ToArrayAsync(token);
            Assert.HasCount(2, deliveries);
            Assert.AreEqual(deliveries[0], deliveries[1]);
            Assert.AreEqual(7, deliveries[0].Version);
            HostLogPage? structuredHistory = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}", token);
            HostLogEntry storedMultiline = structuredHistory!.Items.Single(x => x.MessageId == multiline.MessageId);
            HostLogEntry? storedGap = structuredHistory.Items.Single(x => x.MessageId == gap.MessageId);
            Assert.AreEqual(multiline.Content, storedMultiline.Content);
            Assert.AreEqual(AgentLogGapReason.InvalidEncoding, storedGap.Gap!.Reason);
            Assert.AreEqual(1L, storedGap.Gap.AffectedCount);

            AgentLogRecord windows = new(Guid.CreateVersion7(), item.OccurredAt, """
                <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System><Channel>Sysmon/Operational</Channel><EventID>1</EventID></System>
                <EventData><Data Name="Image">C:\test\run.exe</Data><Data Name="User">test-account</Data></EventData></Event>
                """, "Sysmon", 1, "4", "S-1-5-18", "42");
            AgentLogRecord journal = new(Guid.CreateVersion7(), item.OccurredAt, """
                [{"Encoding":"utf8","Value":"MESSAGE=job=start"},{"Encoding":"base64","Value":"8A=="},{"Encoding":"utf8","Value":"_SYSTEMD_UNIT=example.service"},{"Encoding":"utf8","Value":"_COMM=example"},{"Encoding":"utf8","Value":"TAG=狀態🚀"},{"Encoding":"utf8","Value":"TAG=two\u001F"}]
                """, "test-daemon", null, "4", "1000", "69");
            foreach ((AgentLogSourceKind kind, AgentLogRecord native) in new[] { (AgentLogSourceKind.WindowsEvent, windows), (AgentLogSourceKind.Journal, journal) })
            {
                using HttpResponseMessage received = await client.PostAsJsonAsync("/internal/v1/host-logs",
                    input with { Batch = batch with { BatchId = Guid.CreateVersion7(), SourceId = Guid.CreateVersion7(), SourceKind = kind, Items = [native] } }, token);
                received.EnsureSuccessStatusCode();
            }
            await logs.Database.ExecuteSqlAsync($"UPDATE logs.HostLogs SET Summary = NULL, Channel = NULL WHERE MessageId = {windows.MessageId}", token);
            HostLogPage? duringUpgrade = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&summaryOnly=true&eventId=1", token);
            Assert.AreEqual(@"C:\test\run.exe", duringUpgrade!.Items.Single().Summary);
            Assert.AreEqual("", duringUpgrade.Items.Single().Content);
            await HostLogBackfill.RunAsync(provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>(), token);
            foreach (AgentLogRecord legacy in new[] { windows, journal, multiline })
                await logs.Database.ExecuteSqlAsync($"UPDATE logs.HostLogs SET LayoutId = NULL, EventValues = NULL, Content = {legacy.Content} WHERE MessageId = {legacy.MessageId}", token);
            IDbContextFactory<CentralLogsDbContext> contexts = provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>();
            await HostLogBackfill.CompactAsync(contexts, token);
            await HostLogBackfill.CompactAsync(contexts, token);
            Assert.IsTrue(await logs.HostLogs.AnyAsync(x => x.MessageId == windows.MessageId && x.LayoutId != null && x.Content == "", token));
            string historyUrl = $"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&summaryOnly=true";
            HostLogPage? info = await client.GetFromJsonAsync<HostLogPage>(historyUrl + "&level=Information&eventId=1&provider=Sysmon&channel=Operational&user=account&process=run.exe", token);
            HostLogEntry process = info!.Items.Single();
            Assert.AreEqual(windows.MessageId, process.MessageId);
            Assert.AreEqual(@"C:\test\run.exe", process.Summary);
            Assert.AreEqual("", process.Content);
            HostLogPage? exact = await client.GetFromJsonAsync<HostLogPage>(historyUrl + "&facets=true&exact=true&channel=Operational", token);
            Assert.IsEmpty(exact!.Items);
            Assert.AreEqual(1L, exact.Facets!.Categories.Single(x => x.Channel == "example.service").Count);
            HostLogPage? unit = await client.GetFromJsonAsync<HostLogPage>(historyUrl + "&facets=true&exact=true&channel=example.service&level=Error", token);
            Assert.IsEmpty(unit!.Items);
            Assert.AreEqual(1L, unit.Facets!.Levels.Single(x => x.Level == "Warning").Count);
            HostLogPage? warning = await client.GetFromJsonAsync<HostLogPage>(historyUrl + "&level=Warning", token);
            Assert.AreEqual("job=start", warning!.Items.Single().Summary);
            Assert.AreEqual("example.service", warning.Items.Single().Channel);
            Assert.AreEqual("example", warning.Items.Single().EventProcess);
            HostLogEvidenceView? raw = await client.GetFromJsonAsync<HostLogEvidenceView>($"/internal/v1/host-logs/{input.DeviceId:D}/{input.AgentId:D}/{journal.MessageId:D}", token);
            Assert.AreEqual(journal.Content, raw!.Content);
            string compact = await logs.HostLogs.Where(x => x.MessageId == journal.MessageId).Select(x => x.EventValues!).SingleAsync(token);
            Assert.DoesNotContain("Encoding", compact);
            Assert.Contains("8A==", compact);
            Assert.IsTrue(await logs.HostLogs.AnyAsync(x => x.MessageId == multiline.MessageId && x.EventValues == multiline.Content && x.Content == "", token));
            foreach (string term in new[] { "狀態🚀", "base64\",\"Value\":\"8A==", "TAG=two\\u001F" })
            {
                HostLogPage? matches = await client.GetFromJsonAsync<HostLogPage>(
                    $"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&search={Uri.EscapeDataString(term)}", token);
                Assert.AreEqual(journal.Content, matches!.Items.Single(x => x.MessageId == journal.MessageId).Content, term);
                if (term == "狀態🚀") Assert.AreEqual(multiline.Content, matches.Items.Single(x => x.MessageId == multiline.MessageId).Content);
            }
            Assert.AreEqual("job=start", raw.Fields!.Single(x => x.Name == "MESSAGE").Value);
            using HttpResponseMessage unrelated = await client.GetAsync($"/internal/v1/host-logs/{Guid.CreateVersion7():D}/{input.AgentId:D}/{journal.MessageId:D}", token);
            Assert.AreEqual(HttpStatusCode.NotFound, unrelated.StatusCode);

            AgentLogRecord second = windows with { MessageId = Guid.CreateVersion7(), Content = windows.Content
                .Replace("test-account", "稽核🚀 &amp; test", StringComparison.Ordinal) };
            HostLogSubmission submission = input with { Batch = batch with { BatchId = Guid.CreateVersion7(),
                SourceKind = AgentLogSourceKind.WindowsEvent, Items = [second] } };
            for (int i = 0; i < 2; i++)
            {
                using HttpResponseMessage replay = await client.PostAsJsonAsync("/internal/v1/host-logs", submission, token);
                replay.EnsureSuccessStatusCode();
            }
            Assert.AreEqual(1, await logs.EventLayouts.CountAsync(token));
            Assert.AreEqual(2, await logs.HostLogs.CountAsync(x => x.LayoutId != null && x.EventValues != null && x.Content == "", token));
            Assert.IsFalse(await logs.EventLayouts.AnyAsync(x => x.Pattern.Contains("test-account"), token));
            HostLogEvidenceView? evidenceXml = await client.GetFromJsonAsync<HostLogEvidenceView>(
                $"/internal/v1/host-logs/{input.DeviceId:D}/{input.AgentId:D}/{second.MessageId:D}", token);
            Assert.AreEqual(second.Content, evidenceXml!.Content);
            foreach (string search in new[] { "稽核", ">稽核🚀 &amp; test</Data>", "Name=\"User\"", "Sysmon/Operational" })
            {
                HostLogPage? found = await client.GetFromJsonAsync<HostLogPage>(
                    $"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&facets=true&search={Uri.EscapeDataString(search)}", token);
                Assert.AreEqual(second.Content, found!.Items.Single(x => x.MessageId == second.MessageId).Content, search);
            }
            HostLogSubmission changed = submission with { Batch = submission.Batch with { Items = [second with { Content = windows.Content }] } };
            using HttpResponseMessage conflict = await client.PostAsJsonAsync("/internal/v1/host-logs", changed, token);
            Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);

            async Task SendNewLayoutAsync(string name)
            {
                AgentLogRecord log = second with { MessageId = Guid.CreateVersion7(), Content = second.Content
                    .Replace("Name=\"User\"", "Name=\"SubjectUserName\"", StringComparison.Ordinal)
                    .Replace("稽核", name, StringComparison.Ordinal) };
                HostLogSubmission agent = submission with { AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7(),
                    Batch = submission.Batch with { BatchId = Guid.CreateVersion7(), Items = [log] } };
                using HttpResponseMessage response = await client.PostAsJsonAsync("/internal/v1/host-logs", agent, token);
                response.EnsureSuccessStatusCode();
            }
            await Task.WhenAll(SendNewLayoutAsync("alpha"), SendNewLayoutAsync("beta"));
            Assert.AreEqual(2, await logs.EventLayouts.CountAsync(token));
            Assert.AreEqual(2, await logs.HostLogs.CountAsync(x => x.Layout!.Pattern.Contains("SubjectUserName"), token));
            await logs.Database.MigrateAsync("20261220024615_CoverHostLogFacets", token);
            Assert.AreEqual(journal.Content, await logs.HostLogs.Where(x => x.MessageId == journal.MessageId).Select(x => x.Content).SingleAsync(token));
            Assert.AreEqual(multiline.Content, await logs.HostLogs.Where(x => x.MessageId == multiline.MessageId).Select(x => x.Content).SingleAsync(token));
            Assert.AreEqual(second.Content, await logs.HostLogs.Where(x => x.MessageId == second.MessageId).Select(x => x.Content).SingleAsync(token));
        }, context.CancellationToken);
}
