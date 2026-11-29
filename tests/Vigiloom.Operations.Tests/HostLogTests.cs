using System.Net;
using System.Net.Http.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;
using OtlpLog = OpenTelemetry.Proto.Logs.V1.LogRecord;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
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
    public Task HostAndApplicationLogsShareQuotaAndHostReplayIsDeduplicated() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var services = new ServiceCollection();
            services.AddModuleSqlServer<LogAdmissionDbContext>(database.ConnectionString, "logquota");
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<CentralLogsDbContext>(database.ConnectionString, "logs", migrationHistory: "__EFMigrationsHistory_CentralLogs");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using var provider = services.BuildServiceProvider();
            await using (var db = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (var db = await provider.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (var db = await provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (var db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    HostWorkers.RemoveBackgroundWork(services);
                    services.RemoveAll<IOutboxHandler>();
                    services.AddScoped<IOutboxHandler, TestOutboxHandler>();
                });
            });
            using var client = host.CreateClient();
            var item = new AgentLogRecord(Guid.CreateVersion7(), DateTimeOffset.UtcNow, "login", null, null, null, null, null);
            var batch = new AgentLogBatch(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), DateTimeOffset.UtcNow,
                Guid.CreateVersion7(), AgentLogSourceKind.TextFile, "auth", 1, [item]);
            var input = new HostLogSubmission(Guid.CreateVersion7(), Guid.CreateVersion7(), 0, batch);
            using (var first = await client.PostAsJsonAsync("/internal/v1/host-logs", input, token)) Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            using (var identities = await client.PostAsJsonAsync("/internal/v1/host-logs/identities",
                new HostLogReadRequest(input.AgentId, [item.MessageId, Guid.CreateVersion7()]), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, identities.StatusCode);
                CollectionAssert.AreEquivalent(new[] { item.MessageId }, (await identities.Content.ReadFromJsonAsync<Guid[]>(cancellationToken: token))!);
            }
            using (var read = await client.PostAsJsonAsync("/internal/v1/host-logs/read", new HostLogReadRequest(input.AgentId, [item.MessageId]), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
                var records = await read.Content.ReadFromJsonAsync<HostLogEntry[]>(cancellationToken: token);
                Assert.HasCount(1, records!);
                Assert.AreEqual("login", records![0].Content);
                Assert.AreEqual(item.MessageId, records[0].MessageId);
            }
            using (var other = await client.PostAsJsonAsync("/internal/v1/host-logs/read", new HostLogReadRequest(Guid.CreateVersion7(), [item.MessageId]), token))
                Assert.IsEmpty((await other.Content.ReadFromJsonAsync<HostLogEntry[]>(cancellationToken: token))!);
            using (var invalid = await client.PostAsJsonAsync("/internal/v1/host-logs/read", new HostLogReadRequest(Guid.Empty, [item.MessageId]), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            await using var quota = await provider.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>().CreateDbContextAsync(token);
            var remaining = await quota.Database.SqlQuery<long>($"SELECT Microtokens AS [Value] FROM logquota.Buckets WHERE Kind = 0").SingleAsync(token);
            using (var repeated = await client.PostAsJsonAsync("/internal/v1/host-logs", input, token)) Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
            Assert.AreEqual(remaining, await quota.Database.SqlQuery<long>($"SELECT Microtokens AS [Value] FROM logquota.Buckets WHERE Kind = 0").SingleAsync(token));
            using (var conflicting = await client.PostAsJsonAsync("/internal/v1/host-logs", input with { Batch = batch with { Items = [item with { Content = "changed" }] } }, token))
                Assert.AreEqual(HttpStatusCode.Conflict, conflicting.StatusCode);
            var payload = new OtlpLog { Body = new AnyValue { StringValue = "Application event" } }.ToByteArray();
            var traceId = Enumerable.Repeat((byte)1, 16).ToArray();
            var appLog = new ApplicationLogSubmission(Guid.CreateVersion7(), Guid.CreateVersion7(), null,
                [1], [], "", "", [new ApplicationLogItem(DateTimeOffset.UtcNow, false, false, traceId, null, payload)]);
            using (var application = await client.PostAsJsonAsync("/internal/v1/application-logs", appLog, token))
                Assert.AreEqual(HttpStatusCode.OK, application.StatusCode);
            var appScope = new ApplicationLogScope(appLog.ServiceId, null, appLog.ScopePayload, "", appLog.Items);
            var grouped = new ApplicationLogBatch(appLog.SourceId, [new ApplicationLogResource(new byte[60_000], "", [appScope, appScope])]);
            using (var duplicateApplication = await client.PostAsJsonAsync("/internal/v1/application-logs/grouped", grouped, token))
                Assert.AreEqual(HttpStatusCode.OK, duplicateApplication.StatusCode);
            using (var invalidBatch = await client.PostAsJsonAsync("/internal/v1/application-logs/batch",
                new[] { appLog, appLog with { SourceId = Guid.CreateVersion7() } }, token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidBatch.StatusCode);
            Assert.AreEqual(1, await quota.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM logquota.Buckets WHERE Kind = 2 AND SourceId = {appLog.SourceId}").SingleAsync(token));
            await quota.Database.ExecuteSqlRawAsync("UPDATE logquota.Buckets SET Microtokens = 0, LastRefill = DATEADD(second, 30, SYSDATETIMEOFFSET()) WHERE Kind = 0", token);
            var newHostBatch = batch with { BatchId = Guid.CreateVersion7(), Items = [item with { MessageId = Guid.CreateVersion7() }] };
            using (var limitedHost = await client.PostAsJsonAsync("/internal/v1/host-logs", input with { Batch = newHostBatch }, token))
                Assert.AreEqual(HttpStatusCode.TooManyRequests, limitedHost.StatusCode);
            using (var limited = await client.PostAsJsonAsync("/internal/v1/application-logs", appLog, token))
                Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
            using (var limitedBatch = await client.PostAsJsonAsync("/internal/v1/application-logs/grouped", grouped, token))
                Assert.AreEqual(HttpStatusCode.TooManyRequests, limitedBatch.StatusCode);
            await using var logs = await provider.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await logs.HostLogs.CountAsync(token));
            Assert.AreEqual(3, await logs.LogRecords.CountAsync(token));
            var latest = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/internal/v1/application-logs/{appLog.ServiceId:D}/latest", token);
            Assert.IsTrue(latest.GetProperty("lastReceivedAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-1));
            using var latestBatch = await client.PostAsJsonAsync("/internal/v1/application-logs/latest-by-service", new[] { appLog.ServiceId, Guid.CreateVersion7() }, token);
            latestBatch.EnsureSuccessStatusCode();
            var lastTimes = await latestBatch.Content.ReadFromJsonAsync<ApplicationLogLastReceived[]>(cancellationToken: token);
            Assert.IsNotNull(lastTimes);
            Assert.AreEqual(appLog.ServiceId, lastTimes.Single().ServiceId);
            Assert.IsTrue(lastTimes[0].ReceivedAt > DateTimeOffset.UtcNow.AddMinutes(-1));
            await using var timeline = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(1, await timeline.Set<TimelineRecord>().CountAsync(x => x.Source == "host-log" && x.ResourceId == input.DeviceId, token));
            Assert.Contains("login", (await timeline.Set<TimelineRecord>().SingleAsync(x => x.Source == "host-log", token)).Evidence);
            Assert.AreEqual(3, await timeline.Set<TimelineRecord>().CountAsync(x => x.Source == "service-log" && x.ResourceId == appLog.ServiceId, token));
            var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"));
            var until = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));
            var hostHistory = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}", token);
            var evidence = await client.GetFromJsonAsync<HostLogEvidenceView>($"/internal/v1/host-logs/{input.DeviceId:D}/{input.AgentId:D}/{item.MessageId:D}", token);
            Assert.AreEqual(item.Content, evidence!.Content);
            using (var wrongDevice = await client.GetAsync($"/internal/v1/host-logs/{Guid.CreateVersion7():D}/{input.AgentId:D}/{item.MessageId:D}", token))
                Assert.AreEqual(HttpStatusCode.NotFound, wrongDevice.StatusCode);
            Assert.HasCount(1, hostHistory!.Items);
            Assert.AreEqual(item.MessageId, hostHistory.Items[0].MessageId);
            var otherHost = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{Guid.CreateVersion7():D}?from={from}&until={until}", token);
            Assert.IsEmpty(otherHost!.Items);
            var wrongSource = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&sourceId={Guid.CreateVersion7():D}", token);
            Assert.IsEmpty(wrongSource!.Items);
            using (var badCursor = await client.GetAsync($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&cursor=invalid", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, badCursor.StatusCode);
            var history = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}", token);
            Assert.HasCount(3, history!.Items);
            Assert.HasCount(3, history.Contexts);
            CollectionAssert.AreEqual(payload, history.Items[0].Record);
            var filtered = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=1&traceId={Convert.ToHexString(traceId)}", token);
            Assert.HasCount(3, filtered!.Items);
            var absent = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=1&traceId={new string('2', 32)}", token);
            Assert.IsEmpty(absent!.Items);
            var otherHistory = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{Guid.CreateVersion7():D}?from={from}&to={until}&page=1", token);
            Assert.IsEmpty(otherHistory!.Items);
            using (var invalidTrace = await client.GetAsync($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=1&traceId=abc", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidTrace.StatusCode);
            var events = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}&source=service-log", token);
            Assert.HasCount(3, events!.Items);
            Assert.IsTrue(events.Items.All(entry => entry.Summary.Contains("Application event", StringComparison.Ordinal)));
            var existingLog = await logs.LogRecords.FirstAsync(token);
            for (var i = 0; i < 25; i++)
                logs.LogRecords.Add(new Vigiloom.Operations.Domain.Logs.LogRecord
                {
                    ServiceId = appLog.ServiceId, ContextId = existingLog.ContextId, OccurredAt = existingLog.OccurredAt,
                    ReceivedAt = existingLog.ReceivedAt, RecordPayload = payload
                });
            await logs.SaveChangesAsync(token);
            var firstPage = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}", token);
            var secondPage = await client.GetFromJsonAsync<TelemetryPage<TelemetryLog, TelemetryContext>>($"/internal/v1/application-logs/{appLog.ServiceId:D}?from={from}&to={until}&page=2", token);
            Assert.HasCount(25, firstPage!.Items);
            Assert.IsTrue(firstPage.HasMore);
            Assert.HasCount(3, secondPage!.Items);
            Assert.IsFalse(secondPage.HasMore);
            await quota.Database.ExecuteSqlRawAsync("UPDATE logquota.Buckets SET Microtokens = 1000000000000 WHERE Kind = 0", token);
            var moreItems = Enumerable.Range(0, 26).Select(i => item with { MessageId = Guid.CreateVersion7(), Content = $"event {i}" }).ToArray();
            using (var more = await client.PostAsJsonAsync("/internal/v1/host-logs", input with { Batch = batch with { BatchId = Guid.CreateVersion7(), Items = moreItems } }, token))
                Assert.AreEqual(HttpStatusCode.OK, more.StatusCode);
            var hostFirst = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}", token);
            Assert.HasCount(25, hostFirst!.Items);
            Assert.IsNotNull(hostFirst.NextCursor);
            var hostSecond = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}&cursor={Uri.EscapeDataString(hostFirst.NextCursor)}", token);
            Assert.HasCount(2, hostSecond!.Items);
            Assert.IsNull(hostSecond.NextCursor);
            Assert.AreEqual(27, hostFirst.Items.Concat(hostSecond.Items).Select(x => x.MessageId).Distinct().Count());
            var oldTime = DateTimeOffset.UtcNow.AddDays(-30);
            var oldContext = new Vigiloom.Operations.Domain.Logs.LogContext
            { ServiceId = appLog.ServiceId, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
            logs.LogRecords.Add(new Vigiloom.Operations.Domain.Logs.LogRecord
            { ServiceId = appLog.ServiceId, Context = oldContext, OccurredAt = oldTime, ReceivedAt = oldTime, RecordPayload = payload });
            await logs.SaveChangesAsync(token);
            using (var invalidRetention = await client.PostAsJsonAsync("/internal/v1/application-logs/cleanup", new ApplicationLogCleanupRequest(0), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, invalidRetention.StatusCode);
            using (var cleanup = await client.PostAsJsonAsync("/internal/v1/application-logs/cleanup", new ApplicationLogCleanupRequest(14), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, cleanup.StatusCode);
                var result = await cleanup.Content.ReadFromJsonAsync<ApplicationLogCleanupResult>(cancellationToken: token);
                Assert.AreEqual(1, result!.Logs);
                Assert.AreEqual(1, result.Contexts);
                Assert.IsFalse(result.HasMore);
            }
            Assert.AreEqual(28, await logs.LogRecords.CountAsync(token));
            Assert.AreEqual(3, await logs.LogContexts.CountAsync(token));
            await logs.LogRecords.ExecuteDeleteAsync(token);
            await using (var scope = host.Services.CreateAsyncScope())
                Assert.AreEqual(3L, await scope.ServiceProvider.GetRequiredService<TimelineLogCleanup>().RunAsync(token));
            Assert.AreEqual(27, await timeline.Set<TimelineRecord>().CountAsync(token));
            await using var scheduling = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token);
            Assert.AreEqual(2, await scheduling.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM scheduling.Outbox").SingleAsync(token));
            await quota.Database.ExecuteSqlRawAsync("UPDATE logquota.Buckets SET Microtokens = 1000000000000, LastRefill = SYSDATETIMEOFFSET()", token);
            var sharedResource = new ApplicationLogBatch(appLog.SourceId,
                [new ApplicationLogResource(new byte[60_000], "", Enumerable.Repeat(appScope, 72).ToArray())]);
            using var shared = await client.PostAsJsonAsync("/internal/v1/application-logs/grouped", sharedResource, token);
            Assert.AreEqual(HttpStatusCode.OK, shared.StatusCode);
            Assert.AreEqual(72, await logs.LogRecords.CountAsync(token));
            var multiline = item with { MessageId = Guid.CreateVersion7(), Content = "start\n  continuation\n" };
            var gap = item with { MessageId = Guid.CreateVersion7(), Content = "", Gap = new AgentLogGap(AgentLogGapReason.InvalidEncoding, 1) };
            using (var structured = await client.PostAsJsonAsync("/internal/v1/host-logs",
                input with { Batch = batch with { BatchId = Guid.CreateVersion7(), Items = [multiline, gap] } }, token))
                Assert.AreEqual(HttpStatusCode.OK, structured.StatusCode);
            var structuredHistory = await client.GetFromJsonAsync<HostLogPage>($"/internal/v1/host-logs/{input.DeviceId:D}?from={from}&until={until}", token);
            var storedMultiline = structuredHistory!.Items.Single(x => x.MessageId == multiline.MessageId);
            var storedGap = structuredHistory.Items.Single(x => x.MessageId == gap.MessageId);
            Assert.AreEqual(multiline.Content, storedMultiline.Content);
            Assert.AreEqual(AgentLogGapReason.InvalidEncoding, storedGap.Gap!.Reason);
            Assert.AreEqual(1L, storedGap.Gap.AffectedCount);
        }, context.CancellationToken);

    private sealed class TestOutboxHandler : IOutboxHandler
    {
        public string MessageType => TemporalOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
