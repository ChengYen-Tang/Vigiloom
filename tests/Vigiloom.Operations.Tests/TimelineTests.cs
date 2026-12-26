using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Work;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TimelineTests(TestContext context)
{
    [TestMethod]
    public Task LocalLogBatchesPreserveOrderAndRollBackWithCaller() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using OperationsDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            Guid service = Guid.CreateVersion7();
            DateTimeOffset at = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
            string evidence = new string('文', 4096) + "\n\\\"";
            EventTimelineEntry log = new("service-log", at, service, "service", "應用日誌", "", "/services");
            (EventTimelineEntry Entry, long LogRowId)[] entries = Enumerable.Range(1, 501)
                .Select(i => (i == 501 ? log with { Evidence = evidence, RuleLink = "/rules" } : log, (long)i)).ToArray();

            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            await new TimelineWriter().AppendLocalAsync(entries, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
            TimelineRecord[] saved = await db.Set<TimelineRecord>().AsNoTracking().OrderBy(row => row.RowId).ToArrayAsync(token);
            Assert.AreSequenceEqual(entries.Select(item => item.LogRowId), saved.Select(row => row.LocalLogRowId!.Value));
            Assert.IsTrue(saved.All(row => row.MessageId.Version == 7 && row.ResourceId == service && row.Time.EqualsExact(at.ToUniversalTime())));
            Assert.IsNull(saved[0].RuleLink);
            Assert.AreEqual("/rules", saved[^1].RuleLink);
            Assert.AreEqual(evidence, saved[^1].Evidence);
            await transaction.RollbackAsync(token);
            Assert.IsFalse(await db.Set<TimelineRecord>().AnyAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task RetriedTimelineBatchDoesNotDuplicateEvents() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OperationsDbContext> contexts = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            TimelineWriter writer = new();
            OperationsWorkHandler handler = new(config, new NotificationWriter(), new OperationAuditWriter(), writer);
            Guid service = Guid.CreateVersion7();
            EventTimelineBatch delivery = new(Enumerable.Range(0, 33).Select(i => new EventTimelineDelivery(Guid.CreateVersion7(),
                new EventTimelineEntry("service-trace", DateTimeOffset.UtcNow, service, "service", $"Trace {i}", "evidence", "/services"))).ToArray());
            string payload = JsonSerializer.Serialize(delivery);
            await handler.ExecuteAsync(new(EventTimelineWork.BatchKind, payload, Guid.CreateVersion7().ToString("D")), token);
            await handler.ExecuteAsync(new(EventTimelineWork.BatchKind, payload, Guid.CreateVersion7().ToString("D")), token);
            EventTimelineDelivery first = delivery.Items[0] with { MessageId = Guid.CreateVersion7() };
            EventTimelineBatch conflicting = new([first, first with { Entry = first.Entry with { Evidence = "Different evidence" } }]);
            ServiceWork conflictingWork = new(EventTimelineWork.BatchKind, JsonSerializer.Serialize(conflicting), Guid.CreateVersion7().ToString("D"));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => handler.ExecuteAsync(conflictingWork, token));
            EventTimelineDelivery correlated = delivery.Items[0] with { MessageId = Guid.CreateVersion7(), TraceId = new byte[16],
                Entry = delivery.Items[0].Entry with { Summary = TraceTimelineSummary.Slow } };
            correlated.TraceId[0] = 1;
            EventTimelineDelivery upgraded = correlated with { MessageId = Guid.CreateVersion7(),
                Entry = correlated.Entry with { Summary = TraceTimelineSummary.Failed } };
            EventTimelineBatch correlatedBatch = new([correlated, upgraded, correlated]);
            ServiceWork correlatedWork = new(EventTimelineWork.BatchKind, JsonSerializer.Serialize(correlatedBatch), Guid.CreateVersion7().ToString("D"));
            await using (OperationsDbContext blocker = await contexts.CreateDbContextAsync(token))
            {
                await using IDbContextTransaction held = await blocker.Database.BeginTransactionAsync(token);
                await writer.AppendAsync(correlated, blocker.Database.GetDbConnection(), held.GetDbTransaction(), token);
                Task<string?> waiting = handler.ExecuteAsync(correlatedWork, token);
                try
                {
                    await using OperationsDbContext observer = await contexts.CreateDbContextAsync(token);
                    await WaitUntilBlockedAsync(blocker, observer, token, "", "APPLICATION:%");
                    EventTimelineBatch unrelated = new([delivery.Items[0]]);
                    await handler.ExecuteAsync(new(EventTimelineWork.BatchKind, JsonSerializer.Serialize(unrelated), Guid.CreateVersion7().ToString("D")), token);
                }
                finally
                {
                    await held.CommitAsync(CancellationToken.None);
                    await waiting;
                }
            }
            await using OperationsDbContext verify = await contexts.CreateDbContextAsync(token);
            Assert.AreEqual(34, await verify.Set<TimelineRecord>().CountAsync(token));
            Assert.AreEqual(TraceTimelineSummary.Failed, (await verify.Set<TimelineRecord>().SingleAsync(x => x.TraceId != null, token)).Summary);
            string beforeCompression = (await verify.Database.GetAppliedMigrationsAsync(token))
                .TakeWhile(x => !x.EndsWith("_CompressTimelineRecords", StringComparison.Ordinal)).Last();
            IMigrator migrator = verify.GetService<IMigrator>();
            await migrator.MigrateAsync(beforeCompression, token);
            Assert.AreEqual("NONE", await verify.Database.SqlQueryRaw<string>(
                "SELECT data_compression_desc AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('operations.TimelineRecords') AND index_id = 1").SingleAsync(token));
            await migrator.MigrateAsync(null, token);
            Assert.AreEqual("PAGE", await verify.Database.SqlQueryRaw<string>(
                "SELECT data_compression_desc AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('operations.TimelineRecords') AND index_id = 1").SingleAsync(token));
            TimelineRecord[] entries = await verify.Set<TimelineRecord>().AsNoTracking().OrderBy(x => x.Summary).ToArrayAsync(token);
            Assert.HasCount(34, entries);
            Assert.IsTrue(entries.All(x => x.Evidence == "evidence" && x.Link == "/services"));
        }, context.CancellationToken);

    [TestMethod]
    public Task ErrorTraceUpgradesSlowSummaryAndSlowReplayDoesNotDowngrade() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using OperationsDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            Guid service = Guid.CreateVersion7();
            Guid slowInstance = Guid.CreateVersion7(), errorInstance = Guid.CreateVersion7();
            byte[] traceId = new byte[16];
            traceId[0] = 1;
            DateTimeOffset at = DateTimeOffset.UtcNow;
            EventTimelineDelivery slow = new(Guid.CreateVersion7(),
                new("service-trace", at, service, "service", TraceTimelineSummary.Slow, "Trace evidence", "/services"))
                { TraceId = traceId, InstanceId = slowInstance };
            EventTimelineDelivery error = slow with { MessageId = Guid.CreateVersion7(), InstanceId = errorInstance,
                Entry = slow.Entry with { Summary = TraceTimelineSummary.Failed, Time = at.AddSeconds(1) } };
            TimelineWriter writer = new();
            await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token))
            {
                foreach (EventTimelineDelivery delivery in new[] { slow, error, slow, slow with { MessageId = Guid.CreateVersion7() } })
                    await writer.AppendAsync(delivery, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
                await transaction.CommitAsync(token);
            }
            TimelineRecord saved = await db.Set<TimelineRecord>().AsNoTracking().SingleAsync(token);
            Assert.AreEqual(slow.MessageId, saved.MessageId);
            Assert.AreEqual(TraceTimelineSummary.Failed, saved.Summary);
            Assert.AreEqual(at, saved.Time);
            Guid[] owners = await db.Database.SqlQuery<Guid>($"""
                SELECT [InstanceId] AS [Value] FROM [operations].[TraceFailureInstances] WHERE [TimelineRowId] = {saved.RowId}
                """).ToArrayAsync(token);
            Assert.AreSequenceEqual(new[] { slowInstance, errorInstance }, owners, SequenceOrder.InAnyOrder);
        }, context.CancellationToken);

    [TestMethod]
    public Task TraceCorrelationProceedsWhileAnUnrelatedLogRowIsLocked() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using OperationsDbContext logDb = new(options);
            await logDb.Database.MigrateAsync(token);
            Guid service = Guid.CreateVersion7();
            DateTimeOffset at = DateTimeOffset.UtcNow;
            TimelineRecord log = new() { MessageId = Guid.CreateVersion7(), Source = "service-log", Time = at,
                ResourceId = service, ResourceKind = "service", Summary = "Log", Evidence = "Log", Link = "/services" };
            logDb.Set<TimelineRecord>().Add(log);
            await logDb.SaveChangesAsync(token);

            await using (IDbContextTransaction logTransaction = await logDb.Database.BeginTransactionAsync(token))
            {
                await logDb.Database.ExecuteSqlAsync($"""
                    SELECT [RowId] FROM [operations].[TimelineRecords] WITH (XLOCK, ROWLOCK, INDEX(PK_TimelineRecords)) WHERE [RowId] = {log.RowId}
                    """, token);
                await using OperationsDbContext traceDb = new(options);
                await using IDbContextTransaction traceTransaction = await traceDb.Database.BeginTransactionAsync(token);
                await traceDb.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1500", token);
                byte[] traceId = new byte[16];
                traceId[0] = 1;
                EventTimelineDelivery delivery = new(Guid.CreateVersion7(),
                    new("service-trace", at, service, "service", TraceTimelineSummary.Failed, "Trace", "/services")) { TraceId = traceId };
                await new TimelineWriter().AppendAsync(delivery, traceDb.Database.GetDbConnection(), traceTransaction.GetDbTransaction(), token);
                await traceTransaction.CommitAsync(token);
            }
            Assert.AreEqual(2, await logDb.Set<TimelineRecord>().CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task LocalLogCanAppendWhileIncomingTraceWaitsForItsCorrelationKey() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using OperationsDbContext blocker = new(options);
            await blocker.Database.MigrateAsync(token);
            Guid service = Guid.CreateVersion7();
            byte[] correlation = new byte[16];
            correlation[0] = 1;
            DateTimeOffset at = DateTimeOffset.UtcNow;
            EventTimelineDelivery trace = new(Guid.CreateVersion7(),
                new("service-trace", at, service, "service", TraceTimelineSummary.Failed, "Trace", "/services")) { TraceId = correlation };
            EventTimelineEntry log = new("service-log", at, service, "service", "Log", "Log", "/services");
            TimelineWriter writer = new();

            await using IDbContextTransaction traceFence = await blocker.Database.BeginTransactionAsync(token);
            await blocker.Database.ExecuteSqlAsync($"""
                SELECT ResourceId FROM operations.TimelineRecords WITH (UPDLOCK, HOLDLOCK, INDEX(IX_TimelineRecords_ResourceId_TraceId), FORCESEEK)
                WHERE ResourceId = {service} AND TraceId = {correlation} AND TraceId IS NOT NULL
                """, token);
            Task waitingTrace = AppendDeliveryAsync(options, writer, trace, token);
            try
            {
                await using OperationsDbContext local = new(options);
                await WaitUntilBlockedAsync(blocker, local, token, "INDEX(IX_TimelineRecords_ResourceId_TraceId)");
                await using IDbContextTransaction write = await local.Database.BeginTransactionAsync(token);
                await local.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1500", token);
                await writer.AppendLocalAsync([(log, 42L)], local.Database.GetDbConnection(), write.GetDbTransaction(), token);
                await write.CommitAsync(token);
            }
            finally
            {
                await traceFence.RollbackAsync(CancellationToken.None);
                await waitingTrace;
            }

            Assert.AreEqual(2, await blocker.Set<TimelineRecord>().CountAsync(token));
            Assert.AreEqual(1, await blocker.Set<TimelineRecord>().CountAsync(row => row.LocalLogRowId == 42, token));
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ConcurrentConflictingTraceDeliveryKeepsFirstMessage(bool previousWriter) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using OperationsDbContext first = new(options);
            await first.Database.MigrateAsync(token);
            Guid service = Guid.CreateVersion7();
            byte[] correlation = new byte[16];
            correlation[0] = 1;
            EventTimelineDelivery delivery = new(Guid.CreateVersion7(),
                new("service-trace", DateTimeOffset.UtcNow, service, "service", TraceTimelineSummary.Slow, "Original", "/services")) { TraceId = correlation };
            TimelineWriter writer = new();
            await using IDbContextTransaction held = await first.Database.BeginTransactionAsync(token);
            if (previousWriter)
            {
                await first.Database.ExecuteSqlAsync($"""
                    SELECT RowId FROM operations.TimelineRecords WITH (UPDLOCK, HOLDLOCK, INDEX(IX_TimelineRecords_ResourceId_TraceId), FORCESEEK)
                    WHERE ResourceId = {service} AND TraceId = {correlation} AND TraceId IS NOT NULL;
                    """, token);
            }
            else await writer.AppendAsync(delivery, first.Database.GetDbConnection(), held.GetDbTransaction(), token);

            Task incoming = AppendDeliveryAsync(options, writer, delivery with
            {
                Entry = delivery.Entry with { Summary = TraceTimelineSummary.Failed, Evidence = "Conflicting" }
            }, token);
            bool committed = false;
            try
            {
                await using OperationsDbContext observer = new(options);
                await WaitUntilBlockedAsync(first, observer, token, previousWriter ? "INDEX(IX_TimelineRecords_ResourceId_TraceId)" : "");
                if (previousWriter)
                {
                    // Let the older writer claim the message after the new writer's first lookup.
                    await first.Database.ExecuteSqlAsync($"""
                        SELECT RowId FROM operations.TimelineRecords WITH (UPDLOCK, HOLDLOCK, INDEX(IX_TimelineRecords_MessageId), FORCESEEK)
                        WHERE MessageId = {delivery.MessageId}
                        """, token);
                    first.Add(new TimelineRecord { MessageId = delivery.MessageId, ResourceId = service, TraceId = correlation,
                        Source = delivery.Entry.Source, ResourceKind = delivery.Entry.ResourceKind, Time = delivery.Entry.Time,
                        Summary = delivery.Entry.Summary, Evidence = delivery.Entry.Evidence, Link = delivery.Entry.Link });
                    await first.SaveChangesAsync(token);
                }
                await held.CommitAsync(token);
                committed = true;
            }
            finally
            {
                if (!committed) await held.RollbackAsync(CancellationToken.None);
                InvalidOperationException conflict = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => incoming);
                Assert.AreEqual("A different timeline event already uses this message ID.", conflict.Message);
            }
            TimelineRecord record = await first.Set<TimelineRecord>().AsNoTracking().SingleAsync(token);
            Assert.AreEqual(TraceTimelineSummary.Slow, record.Summary);
            Assert.AreEqual("Original", record.Evidence);
        }, context.CancellationToken);

    private static async Task AppendDeliveryAsync(DbContextOptions<OperationsDbContext> options, TimelineWriter writer,
        EventTimelineDelivery delivery, CancellationToken token)
    {
        await using OperationsDbContext receiver = new(options);
        await using IDbContextTransaction transaction = await receiver.Database.BeginTransactionAsync(token);
        await writer.AppendAsync(delivery, receiver.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
        await transaction.CommitAsync(token);
    }

    private static async Task WaitUntilBlockedAsync(OperationsDbContext blocker, OperationsDbContext observer, CancellationToken token,
        string waitingStatement, string waitingResource = "%")
    {
        int session = await blocker.Database.SqlQueryRaw<int>("SELECT CONVERT(int, @@SPID) AS [Value]").SingleAsync(token);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (await observer.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests AS request
            OUTER APPLY sys.dm_exec_sql_text(request.sql_handle) AS command
            WHERE request.blocking_session_id = {session}
                AND request.wait_resource LIKE {waitingResource}
                AND ({waitingStatement} = '' OR CHARINDEX({waitingStatement},
                    SUBSTRING(command.text, request.statement_start_offset / 2 + 1,
                        (CASE WHEN request.statement_end_offset = -1 THEN DATALENGTH(command.text)
                            ELSE request.statement_end_offset END - request.statement_start_offset) / 2 + 1)) > 0)
            """).SingleAsync(deadline.Token) == 0)
            await Task.Delay(20, deadline.Token);
    }

    [TestMethod]
    public Task HealthTimelineCleanupPreservesRecentAndOtherSources() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OperationsDbContext> factory = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            Guid resource = Guid.CreateVersion7();
            await using (OperationsDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                foreach ((string source, DateTimeOffset time) in new[] { ("service-health", DateTimeOffset.UtcNow.AddDays(-366)), ("service-health", DateTimeOffset.UtcNow), ("service-trace", DateTimeOffset.UtcNow.AddDays(-366)) })
                    db.Set<TimelineRecord>().Add(new TimelineRecord { MessageId = Guid.CreateVersion7(), Source = source, Time = time,
                        ResourceId = resource, ResourceKind = "service", Summary = "summary", Evidence = "evidence", Link = "/services" });
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(1, await new TimelineLogCleanup(factory).RunHealthBatchAsync(365, token));
            await using OperationsDbContext verify = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(2, await verify.Set<TimelineRecord>().CountAsync(token));
            Assert.AreEqual(1, await verify.Set<TimelineRecord>().CountAsync(x => x.Source == "service-trace", token));
            Assert.AreEqual(1, await new TimelineLogCleanup(factory).RunTraceBatchAsync(7, token));
            Assert.AreEqual(1, await verify.Set<TimelineRecord>().CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    public Task EventsAreDeduplicatedAndFilteredByResourceGroup() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<OperationsDbContext>(database.ConnectionString, "operations");
            services.AddModuleSqlServer<SchedulingDbContext>(database.ConnectionString, "scheduling");
            using ServiceProvider provider = services.BuildServiceProvider();
            await using (OperationsDbContext db = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Operations"] = database.ConnectionString }).Build();
            OperationsWorkHandler handler = new(config, new NotificationWriter(), new OperationAuditWriter(), new TimelineWriter());
            Guid device = Guid.CreateVersion7();
            Guid service = Guid.CreateVersion7();
            Guid groupId = Guid.CreateVersion7();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            EventTimelineDelivery hostEntry = new(Guid.CreateVersion7(), new("host-log", now, device, "device", "Host event", "reference", $"/devices/{device:D}"));
            EventTimelineDelivery serviceEntry = new(Guid.CreateVersion7(), new("service-health", now, service, "service", "服務健康檢查：Healthy", "reference", $"/services/{service:D}"));
            foreach (EventTimelineDelivery? item in new[] { hostEntry, serviceEntry })
            {
                ServiceWork delivery = new(EventTimelineWork.Kind, JsonSerializer.Serialize(item), Guid.CreateVersion7().ToString("D"));
                await handler.ExecuteAsync(delivery, token);
                await handler.ExecuteAsync(delivery with { DeliveryId = Guid.CreateVersion7().ToString("D") }, token);
            }
            EventTimelineDelivery conflicting = hostEntry with { Entry = hostEntry.Entry with { Summary = "Changed" } };
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(new(EventTimelineWork.Kind,
                JsonSerializer.Serialize(conflicting), Guid.CreateVersion7().ToString("D")), token));
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString, ["Services:Resources:Url"] = "http://localhost/" }));
                web.ConfigureTestServices(s =>
                {
                    HostWorkers.RemoveBackgroundWork(s);
                    s.AddHttpClient("Resources").ConfigurePrimaryHttpMessageHandler(() => new GroupHandler(new(groupId, [device], [])));
                });
            });
            using HttpClient client = host.CreateClient();
            string from = Uri.EscapeDataString(now.AddMinutes(-1).ToString("O"));
            string until = Uri.EscapeDataString(now.AddMinutes(1).ToString("O"));
            EventTimelinePage? all = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}", token);
            Assert.HasCount(2, all!.Items);
            EventTimelinePage? filtered = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}&groupId={groupId:D}", token);
            Assert.AreEqual(device, filtered!.Items.Single().ResourceId);
            EventTimelinePage? outsideSelf = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}&excludeSelf=true", token);
            Assert.AreEqual(service, Assert.ContainsSingle(outsideSelf!.Items).ResourceId);
            EventTimelinePage? recovered = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}&recovered=true", token);
            Assert.AreEqual(service, Assert.ContainsSingle(recovered!.Items).ResourceId);
            EventTimelinePage? incidents = await client.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?from={from}&until={until}&recovered=false", token);
            Assert.IsEmpty(incidents!.Items);
            Guid other = Guid.CreateVersion7();
            foreach (Guid id in new[] { device, other })
            {
                EventTimelineDelivery finding = new(Guid.CreateVersion7(),
                    new("vulnerability", now, id, "device", "Finding", "reference", $"/devices/{id:D}"));
                await handler.ExecuteAsync(new(EventTimelineWork.Kind, JsonSerializer.Serialize(finding), Guid.CreateVersion7().ToString("D")), token);
            }
            string security = $"/internal/v1/events?from={from}&until={until}&securityOnly=true";
            EventTimelinePage? inside = await client.GetFromJsonAsync<EventTimelinePage>($"{security}&groupId={groupId:D}", token);
            EventTimelinePage? outside = await client.GetFromJsonAsync<EventTimelinePage>($"{security}&excludeSelf=true", token);
            Assert.AreEqual(device, Assert.ContainsSingle(inside!.Items).ResourceId);
            Assert.AreEqual(other, Assert.ContainsSingle(outside!.Items).ResourceId);
            string countPath = $"/internal/v1/events/security-count?from={from}&until={until}";
            Assert.AreEqual(1, await client.GetFromJsonAsync<int>($"{countPath}&groupId={groupId:D}", token));
            await using (OperationsDbContext db = await provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token))
            {
                for (int index = 0; index < 51; index++)
                    db.Set<TimelineRecord>().Add(new TimelineRecord
                    {
                        MessageId = Guid.CreateVersion7(), ResourceId = device, ResourceKind = "device",
                        Time = now, Source = "sigma", Summary = "Finding", Link = "", Evidence = ""
                    });
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(51, await client.GetFromJsonAsync<int>($"{countPath}&groupId={groupId:D}", token));
            Assert.AreEqual(1, await client.GetFromJsonAsync<int>(countPath, token));
            Guid actor = Guid.CreateVersion7();
            OperationAudit access = new(actor, actor, now, new EventTimelineAccessed(now.AddMinutes(-1), now.AddMinutes(1), groupId, null, 1, 1, false));
            using (HttpResponseMessage saved = await client.PostAsJsonAsync("/internal/v1/audit/event-access", access, token))
                Assert.AreEqual(HttpStatusCode.NoContent, saved.StatusCode);
            OperationAuditPage? audit = await client.GetFromJsonAsync<OperationAuditPage>($"/internal/v1/audit/event-timeline?from={from}&to={until}", token);
            Assert.AreEqual(actor, Assert.ContainsSingle(audit!.Items).ActorId);
            EventTimelineDelivery wrongKind = hostEntry with { MessageId = Guid.CreateVersion7(), Entry = hostEntry.Entry with { ResourceKind = "service" } };
            await Assert.ThrowsAsync<ArgumentException>(() => handler.ExecuteAsync(new(EventTimelineWork.Kind,
                JsonSerializer.Serialize(wrongKind), Guid.CreateVersion7().ToString("D")), token));
        }, context.CancellationToken);

    private sealed class GroupHandler(GroupMembers members) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(members) });
    }
}
