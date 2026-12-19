using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Network.Application.SpeedTests;
using Vigiloom.Network.Domain.SpeedTests;
using Vigiloom.Network.Persistence;
using Vigiloom.Network.Tests.Fixtures;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Testing.SpeedTests;

namespace Vigiloom.Network.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SpeedSqlTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task NewSettings_DefaultToHourlyAutomaticSpeedTests() => WithDatabase(async (factory, token) =>
    {
        SpeedQueue queue = new(factory);
        Assert.IsNull(await queue.ClaimAsync(token));
        await using NetworkDbContext db = factory.CreateDbContext();
        Assert.IsTrue(await db.SpeedSettings.AnyAsync(s => s.Name == "central", token));
        List<string> statements = [];
        DbContextOptions<NetworkDbContext> options = new DbContextOptionsBuilder<NetworkDbContext>()
            .UseSqlServer(db.Database.GetConnectionString())
            .LogTo(statements.Add, [RelationalEventId.CommandExecuted, RelationalEventId.TransactionStarted]).Options;
        Assert.IsNull(await new SpeedQueue(new Factory(options)).ClaimAsync(token));
        Assert.HasCount(1, statements, "An idle poll should execute only one query without opening a transaction.");
        SpeedSettingsSnapshot settings = await new SpeedSettings(factory, new OperationAuditWriter()).GetAsync(token);
        Assert.IsTrue(settings.Automatic);
        Assert.AreEqual(1, settings.IntervalHours);
        Assert.IsNotNull(settings.NextAutomaticAt);
    });

    [TestMethod]
    public Task UpgradeTimeout_AdjustsSettingsAndQueuedRunsOnly() => WithIsolatedDatabase(async (factory, token) =>
    {
        await new SpeedSettings(factory, new OperationAuditWriter()).GetAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SpeedRun queued = new() { Location = "queued", RequestId = Guid.CreateVersion7(), RequestedAt = now, TimeoutSeconds = 10, State = SpeedTestState.Queued };
        SpeedRun running = new() { Location = "running", RequestId = Guid.CreateVersion7(), RequestedAt = now, TimeoutSeconds = 10, State = SpeedTestState.Running };
        SpeedRun completed = new() { Location = "completed", RequestId = Guid.CreateVersion7(), RequestedAt = now, TimeoutSeconds = 10, State = SpeedTestState.Success };
        await using NetworkDbContext db = factory.CreateDbContext();
        await db.GetService<IMigrator>().MigrateAsync("20261102023341_ScheduleSpeedTests", token);
        await db.Database.ExecuteSqlRawAsync("UPDATE network.SpeedSettings SET TimeoutSeconds = 10 WHERE Name = N'central'", token);
        db.SpeedRuns.AddRange(queued, running, completed);
        await db.SaveChangesAsync(token);
        await db.GetService<IMigrator>().MigrateAsync(null, token);
        db.ChangeTracker.Clear();
        Assert.AreEqual(40, (await db.SpeedSettings.SingleAsync(x => x.Name == "central", token)).TimeoutSeconds);
        Assert.AreEqual(40, (await db.SpeedRuns.SingleAsync(x => x.Id == queued.Id, token)).TimeoutSeconds);
        Assert.AreEqual(10, (await db.SpeedRuns.SingleAsync(x => x.Id == running.Id, token)).TimeoutSeconds);
        Assert.AreEqual(10, (await db.SpeedRuns.SingleAsync(x => x.Id == completed.Id, token)).TimeoutSeconds);
    });

    [TestMethod]
    public Task UpgradeRetention_PreservesExistingSettingsAndResults() => WithIsolatedDatabase(async (factory, token) =>
    {
        SpeedSettings settings = new(factory, new OperationAuditWriter());
        SpeedSettingsSnapshot initial = await settings.GetAsync(token);
        Assert.IsNotNull(await settings.UpdateAsync(new(false, 12, 100, 45, initial.Version), Guid.CreateVersion7(), token));
        Guid runId = Guid.CreateVersion7();
        await using NetworkDbContext db = factory.CreateDbContext();
        db.SpeedRuns.Add(new SpeedRun { Id = runId, RequestId = Guid.CreateVersion7(), RequestedAt = DateTimeOffset.UtcNow, State = SpeedTestState.Success });
        await db.SaveChangesAsync(token);
        await db.GetService<IMigrator>().MigrateAsync("20261102220000_SpeedTimeoutMinimum", token);
        await db.GetService<IMigrator>().MigrateAsync(null, token);
        db.ChangeTracker.Clear();
        SpeedSetting actual = await db.SpeedSettings.SingleAsync(x => x.Name == "central", token);
        Assert.AreEqual(365, actual.RetentionDays);
        Assert.AreEqual(0L, actual.RetentionDeletedTotal);
        Assert.IsFalse(actual.Automatic);
        Assert.AreEqual(12, actual.IntervalHours);
        Assert.IsTrue(await db.SpeedRuns.AnyAsync(x => x.Id == runId, token));
    });

    [TestMethod]
    public Task UpgradeSchedule_PreservesCustomSettingsAndHistory() => WithIsolatedDatabase(async (factory, token) =>
    {
        SpeedSettings settings = new(factory, new OperationAuditWriter());
        await settings.GetAsync(token);
        Guid runId = Guid.CreateVersion7();
        await using (NetworkDbContext db = factory.CreateDbContext())
        {
            db.SpeedRuns.Add(new SpeedRun { Id = runId, RequestId = Guid.CreateVersion7(), RequestedAt = DateTimeOffset.UtcNow, State = SpeedTestState.NoServer });
            await db.SaveChangesAsync(token);
            await db.GetService<IMigrator>().MigrateAsync("20261101172257_SpeedTests", token);
            await db.Database.ExecuteSqlRawAsync("UPDATE network.SpeedSettings SET Automatic=0, MaxMiB=200, UpdatedBy=NULL, ConsentPolicy=NULL, NextAutomaticAt=NULL WHERE Name=N'central'", token);
            await db.GetService<IMigrator>().MigrateAsync(null, token);
        }
        SpeedSettingsSnapshot upgraded = await settings.GetAsync(token);
        Assert.IsTrue(upgraded.Automatic);
        Assert.AreEqual(2048, upgraded.MaxMiB);
        Assert.IsNotNull(upgraded.NextAutomaticAt);
        Assert.IsNotNull(await new SpeedHistory(factory).GetAsync(runId, token));
        await using (NetworkDbContext db = factory.CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261101172257_SpeedTests", token);
            await db.Database.ExecuteSqlAsync($"UPDATE network.SpeedSettings SET Automatic=0, MaxMiB=123, UpdatedBy={Guid.CreateVersion7()}, NextAutomaticAt=NULL WHERE Name=N'central'", token);
            await db.GetService<IMigrator>().MigrateAsync(null, token);
        }
        SpeedSettingsSnapshot customized = await settings.GetAsync(token);
        Assert.IsFalse(customized.Automatic);
        Assert.AreEqual(123, customized.MaxMiB);
        Assert.IsNull(customized.NextAutomaticAt);
        Assert.IsNotNull(await new SpeedHistory(factory).GetAsync(runId, token));
    });
    [TestMethod]
    public Task PooledContexts_CanWriteConcurrentlyWithoutSharingState() => WithDatabase(async (factory, token) =>
    {
        string connection;
        await using (NetworkDbContext context = factory.CreateDbContext()) connection = context.Database.GetDbConnection().ConnectionString;
        ServiceCollection services = new();
        services.AddModuleSqlServer<NetworkDbContext>(connection, "network", pooled: true);
        using ServiceProvider provider = services.BuildServiceProvider();
        IDbContextFactory<NetworkDbContext> pooled = provider.GetRequiredService<IDbContextFactory<NetworkDbContext>>();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid firstId = Guid.CreateVersion7();
        Guid secondId = Guid.CreateVersion7();
        await using (NetworkDbContext first = await pooled.CreateDbContextAsync(token))
        await using (NetworkDbContext second = await pooled.CreateDbContextAsync(token))
        {
            Assert.AreNotSame(first, second);
            first.SpeedRuns.Add(new SpeedRun { Id = firstId, RequestId = Guid.CreateVersion7(), RequestedAt = now, State = SpeedTestState.NoServer });
            second.SpeedRuns.Add(new SpeedRun { Id = secondId, RequestId = Guid.CreateVersion7(), RequestedAt = now, State = SpeedTestState.NoServer });
            await Task.WhenAll(first.SaveChangesAsync(token), second.SaveChangesAsync(token));
        }
        await using NetworkDbContext check = await pooled.CreateDbContextAsync(token);
        Assert.IsEmpty(check.ChangeTracker.Entries());
        Assert.AreEqual(2, await check.SpeedRuns.CountAsync(x => x.Id == firstId || x.Id == secondId, token));
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ScheduleConcurrencyCancellationAndRecovery(bool snapshotReads) => WithDatabase(async (factory, token) =>
    {
        SpeedQueue queue = new(factory); SpeedSettings settings = new(factory, new OperationAuditWriter());
        Guid actor = Guid.CreateVersion7(); Guid request = Guid.CreateVersion7();
        SpeedSettingsSnapshot initial = await settings.GetAsync(token);
        SpeedSettingsSnapshot? saved = await settings.UpdateAsync(new(true, 6, 5, 40, initial.Version), actor, token);
        Assert.IsNotNull(saved);
        Assert.IsNull(await settings.UpdateAsync(new(true, 6, 5, 40, initial.Version), actor, token));
        await SetAutomaticDueAsync(factory, token);
        SpeedRequestResult[] competing = await Task.WhenAll(queue.RequestAsync(request, token), queue.RequestAsync(request, token));
        Assert.AreEqual(competing[0].RunId, competing[1].RunId);
        await SetAutomaticDueAsync(factory, token);
        Assert.AreEqual(SpeedRequestStatus.Busy, (await queue.RequestAsync(Guid.CreateVersion7(), token)).Status);
        SpeedLease?[]? claims = await Task.WhenAll(queue.ClaimAsync(token), queue.ClaimAsync(token));
        SpeedLease lease = claims.Single(x => x is not null)!;
        Assert.IsTrue(await queue.MayContinueAsync(lease, token));
        SpeedSettingsSnapshot beforeDisable = await settings.GetAsync(token);
        Assert.IsNotNull(await settings.UpdateAsync(new(false, 6, 5, 40, beforeDisable.Version), actor, token));
        Assert.IsFalse(await queue.MayContinueAsync(lease, token));
        Assert.IsTrue(await queue.CompleteAsync(lease, new(SpeedTestState.Success, "fixture", DownloadMbps: 10, UploadMbps: 5, Bytes: 1024), token));
        SpeedRunDetails? detail = await new SpeedHistory(factory).GetAsync(lease.Id, token);
        Assert.IsNotNull(detail); Assert.AreEqual(SpeedTestState.Cancelled, detail.Summary.State);
        Assert.IsFalse(await queue.CompleteAsync(lease, new(SpeedTestState.Success), token));
        SpeedSettingsSnapshot current = await settings.GetAsync(token);
        Assert.IsNotNull(await settings.UpdateAsync(new(true, 6, 5, 40, current.Version), actor, token));
        await SetAutomaticDueAsync(factory, token);
        SpeedRequestResult? next = await queue.RequestAsync(Guid.CreateVersion7(), token);
        SpeedLease? abandoned = await queue.ClaimAsync(token); Assert.IsNotNull(abandoned);
        await using (NetworkDbContext db = factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE network.SpeedRuns SET LeaseUntil = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE State=1", token);
        Assert.IsNull(await queue.ClaimAsync(token));
        Assert.IsFalse(await queue.CompleteAsync(abandoned, new(SpeedTestState.Success), token));
        Assert.AreEqual(SpeedTestState.Interrupted, (await new SpeedHistory(factory).GetAsync(next.RunId!.Value, token))!.Summary.State);
    }, snapshotReads);

    [TestMethod]
    public Task AutomaticSchedule_ClaimsOnceAndStopsWhenDisabled() => WithDatabase(async (factory, token) =>
    {
        SpeedQueue queue = new(factory);
        SpeedSettings settings = new(factory, new OperationAuditWriter());
        Guid actor = Guid.CreateVersion7();
        SpeedSettingsSnapshot initial = await settings.GetAsync(token);
        Assert.IsTrue(initial.Automatic);
        SpeedSettingsSnapshot? enabled = await settings.UpdateAsync(new(true, 6, 100, 40, initial.Version), actor, token);
        Assert.IsNotNull(enabled);
        Assert.IsNotNull(enabled.NextAutomaticAt);
        Assert.IsGreaterThan(DateTimeOffset.UtcNow.AddHours(4), enabled.NextAutomaticAt.Value);
        Assert.IsLessThan(DateTimeOffset.UtcNow.AddHours(8), enabled.NextAutomaticAt.Value);
        await SetAutomaticDueAsync(factory, token);
        SpeedRequestResult[] requests = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => queue.RequestAsync(Guid.CreateVersion7(), token)));
        SpeedRequestResult? accepted = requests.Single(x => x.Status == SpeedRequestStatus.Accepted);
        Assert.AreEqual(3, requests.Count(x => x.Status == SpeedRequestStatus.NotDue));
        Assert.IsNotNull(accepted.RunId);
        await SetAutomaticDueAsync(factory, token);
        Assert.AreEqual(SpeedRequestStatus.Busy, (await queue.RequestAsync(Guid.CreateVersion7(), token)).Status);
        SpeedRunDetails? queued = await new SpeedHistory(factory).GetAsync(accepted.RunId.Value, token);
        Assert.IsNotNull(queued);
        Assert.IsTrue(queued.Summary.Automatic);
        Assert.AreEqual("central", queued.Summary.Location);
        Assert.AreEqual(100, queued.MaxMiB);
        Assert.AreEqual(40, queued.TimeoutSeconds);

        SpeedSettingsSnapshot? current = await settings.GetAsync(token);
        SpeedSettingsSnapshot? disabled = await settings.UpdateAsync(new(false, 6, 100, 40, current.Version), actor, token);
        Assert.IsNotNull(disabled);
        Assert.IsNull(disabled.NextAutomaticAt);
        Assert.AreEqual(SpeedTestState.Cancelled, (await new SpeedHistory(factory).GetAsync(accepted.RunId.Value, token))!.Summary.State);
        Assert.IsNull(await queue.ClaimAsync(token));

        SpeedSettingsSnapshot? reenabled = await settings.UpdateAsync(new(true, 6, 100, 40, disabled.Version), actor, token);
        Assert.IsNotNull(reenabled);
        await SetAutomaticDueAsync(factory, token);
        SpeedRequestResult running = await queue.RequestAsync(Guid.CreateVersion7(), token);
        Assert.AreEqual(SpeedRequestStatus.Accepted, running.Status);
        SpeedLease? lease = await queue.ClaimAsync(token);
        Assert.IsNotNull(lease);
        Assert.IsTrue(await queue.MayContinueAsync(lease, token));
        current = await settings.GetAsync(token);
        Assert.IsNotNull(await settings.UpdateAsync(new(false, 6, 100, 40, current.Version), actor, token));
        Assert.IsFalse(await queue.MayContinueAsync(lease, token));
        Assert.IsTrue(await queue.CompleteAsync(lease, new(SpeedTestState.Success, DownloadMbps: 10, UploadMbps: 5), token));
        Assert.AreEqual(SpeedTestState.Cancelled, (await new SpeedHistory(factory).GetAsync(lease.Id, token))!.Summary.State);
    });

    private static async Task SetAutomaticDueAsync(Factory factory, CancellationToken token)
    {
        await using NetworkDbContext db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE network.SpeedSettings SET NextAutomaticAt = DATEADD(minute,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE Name=N'central'", token);
    }

    [TestMethod]
    public Task HistoryKeepsPartialValuesAndMissingMeasurementsDistinct() => WithDatabase(async (factory, token) =>
    {
        DateTimeOffset now = DateTimeOffset.UtcNow; Guid failed;
        await using (NetworkDbContext db = factory.CreateDbContext())
        {
            SpeedRun noData = new() { RequestId = Guid.CreateVersion7(), State = SpeedTestState.NoServer, RequestedAt = now, CompletedAt = now };
            failed = noData.Id;
            db.SpeedRuns.Add(noData);
            db.SpeedRuns.Add(new SpeedRun { RequestId = Guid.CreateVersion7(), State = SpeedTestState.BudgetExceeded, RequestedAt = now.AddSeconds(1), CompletedAt = now,
                DownloadMbps = 42, Bytes = 1024, Server = "speedtest.example.com" });
            await db.SaveChangesAsync(token);
        }
        SpeedHistory history = new(factory);
        SpeedHistoryPage page = await history.QueryAsync(new(now.AddDays(-1), now.AddDays(1)), token);
        Assert.HasCount(2, page.Items); Assert.HasCount(2, page.Trend);
        Assert.IsNull(page.LatestSuccessfulRun);
        SpeedRunDetails? detail = await history.GetAsync(failed, token); Assert.IsNotNull(detail);
        Assert.IsNull(detail.Summary.DownloadMbps); Assert.IsNull(detail.Summary.Bytes);
        Assert.IsNull(await history.GetAsync(Guid.CreateVersion7(), token));
        await Assert.ThrowsAsync<ArgumentException>(() => history.QueryAsync(new(now.AddDays(-90), now), token));
    });

    [TestMethod]
    public Task History_FiltersSortsAndPagesConsistently() => WithDatabase(async (factory, token) =>
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using (NetworkDbContext db = factory.CreateDbContext())
        {
            for (int i = 1; i <= 51; i++)
                db.SpeedRuns.Add(new SpeedRun { RequestId = Guid.CreateVersion7(), State = SpeedTestState.Success,
                    RequestedAt = start.AddMinutes(i), Server = "Taipei test server", DownloadMbps = i, UploadMbps = 100 - i });
            db.SpeedRuns.Add(new SpeedRun { RequestId = Guid.CreateVersion7(), State = SpeedTestState.Success,
                RequestedAt = start.AddMinutes(52), Server = "Other server", DownloadMbps = 1000 });
            await db.SaveChangesAsync(token);
        }

        SpeedHistory history = new(factory);
        SpeedHistoryQuery query = new(start, start.AddDays(1), "Taipei", "download", true);
        SpeedHistoryPage first = await history.QueryAsync(query, token);
        SpeedHistoryPage second = await history.QueryAsync(query with { Page = 2 }, token);
        Assert.AreEqual(51, first.Total);
        Assert.HasCount(50, first.Items);
        Assert.HasCount(1, second.Items);
        Assert.AreEqual(51d, first.Items[0].DownloadMbps);
        Assert.AreEqual(2d, first.Items[^1].DownloadMbps);
        Assert.AreEqual(1d, second.Items[0].DownloadMbps);
        Assert.AreEqual(51d, second.LatestSuccessfulRun?.DownloadMbps);
        Assert.HasCount(51, first.Trend);
        Assert.AreEqual(1d, first.Trend[0].DownloadMbps);
        Assert.AreEqual(51d, first.Trend[^1].DownloadMbps);
        Assert.IsNotNull(await history.GetAsync(second.Items[0].Id, token));
        SpeedHistoryPage ascending = await history.QueryAsync(query with { Sort = "upload", Descending = false }, token);
        Assert.AreEqual(49d, ascending.Items[0].UploadMbps);
        Assert.AreEqual(98d, ascending.Items[^1].UploadMbps);
    });

    [TestMethod]
    public Task Runner_PersistsFailedAndTimedOutRunsWithoutZeroSpeeds() => WithIsolatedDatabase(async (factory, token) =>
    {
        SpeedQueue queue = new(factory);
        SpeedSettings settings = new(factory, new OperationAuditWriter());
        Guid actor = Guid.CreateVersion7();
        SpeedSettingsSnapshot initial = await settings.GetAsync(token);
        Assert.IsNotNull(await settings.UpdateAsync(new(true, 6, 5, 40, initial.Version), actor, token));
        foreach ((SpeedTestState state, string code) in new[] { (SpeedTestState.NoServer, "no_valid_servers"), (SpeedTestState.TimedOut, "timeout"),
            (SpeedTestState.Failed, "provider_error"), (SpeedTestState.Cancelled, "cancelled") })
        {
            await SetAutomaticDueAsync(factory, token);
            SpeedRequestResult request = await queue.RequestAsync(Guid.CreateVersion7(), token);
            Assert.AreEqual(SpeedRequestStatus.Accepted, request.Status);
            Assert.IsNotNull(request.RunId);
            SpeedRunner runner = new(queue, new FixedProbe(new(state, DiagnosticCode: code)), NullLogger<SpeedRunner>.Instance);
            await runner.RunOnceAsync(token);
            SpeedRunDetails? detail = await new SpeedHistory(factory).GetAsync(request.RunId.Value, token);
            Assert.IsNotNull(detail);
            Assert.AreEqual(state, detail.Summary.State);
            Assert.AreEqual(code, detail.DiagnosticCode);
            Assert.AreEqual("central", detail.Summary.Location);
            Assert.IsNotNull(detail.Summary.CompletedAt);
            Assert.IsNull(detail.Summary.DownloadMbps);
            Assert.IsNull(detail.Summary.UploadMbps);
        }
        await SetAutomaticDueAsync(factory, token);
        SpeedRequestResult active = await queue.RequestAsync(Guid.CreateVersion7(), token);
        Assert.IsNotNull(active.RunId);
        WaitingProbe waiting = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task activeRun = new SpeedRunner(queue, waiting, NullLogger<SpeedRunner>.Instance).RunOnceAsync(stop.Token);
        try
        {
            await waiting.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.IsTrue(await queue.CancelAsync(active.RunId.Value, token));
            await activeRun.WaitAsync(TimeSpan.FromSeconds(5), token);
            SpeedRunDetails? cancelled = await new SpeedHistory(factory).GetAsync(active.RunId.Value, token);
            Assert.IsNotNull(cancelled);
            Assert.AreEqual(SpeedTestState.Cancelled, cancelled.Summary.State);
            Assert.AreEqual("cancelled", cancelled.DiagnosticCode);
            Assert.AreEqual(8d, cancelled.Summary.DownloadMbps);
            Assert.IsNull(cancelled.Summary.UploadMbps);
        }
        finally
        {
            await stop.CancelAsync();
            try { await activeRun.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    });

    [TestMethod]
    [DoNotParallelize]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Runner_RealClientPersistsMeasurementAndHistory() => WithDatabase(async (factory, token) =>
    {
        SpeedSettings settings = new(factory, new OperationAuditWriter());
        SpeedQueue queue = new(factory);
        Guid actor = Guid.CreateVersion7();
        SpeedSettingsSnapshot initial = await settings.GetAsync(token);
        Assert.IsNotNull(await settings.UpdateAsync(new(true, 6, 200, 60, initial.Version), actor, token));
        await SetAutomaticDueAsync(factory, token);
        SpeedRequestResult request = await queue.RequestAsync(Guid.CreateVersion7(), token);
        Assert.AreEqual(SpeedRequestStatus.Accepted, request.Status);
        Assert.IsNotNull(request.RunId);

        ControlledPhaseHandler handler = new();
        SpeedtestNetProbe probe = new(new ControlledPhaseFactory(handler), 2000, 4);
        SpeedRunner runner = new(queue, probe, NullLogger<SpeedRunner>.Instance);
        await runner.RunOnceAsync(token);

        SpeedHistory history = new(factory);
        SpeedRunDetails? detail = await history.GetAsync(request.RunId.Value, token);
        Assert.IsNotNull(detail);
        Assert.AreEqual(SpeedTestState.Success, detail.Summary.State);
        Assert.AreEqual("central", detail.Summary.Location);
        Assert.AreEqual("Example (#1) · speedtest.example.com", detail.Summary.Server);
        Assert.AreEqual("Taipei", detail.City);
        Assert.IsNotNull(detail.Summary.StartedAt);
        Assert.IsNotNull(detail.Summary.CompletedAt);
        Assert.IsNotNull(detail.Summary.DownloadMbps);
        Assert.IsGreaterThan(0d, detail.Summary.DownloadMbps.Value);
        Assert.IsNotNull(detail.Summary.UploadMbps);
        Assert.IsGreaterThan(0d, detail.Summary.UploadMbps.Value);
        Assert.IsNotNull(detail.Summary.Bytes);
        Assert.IsGreaterThan(0L, detail.Summary.Bytes.Value);
        Assert.IsNull(detail.Isp);
        SpeedHistoryPage page = await history.QueryAsync(new(detail.Summary.RequestedAt.AddMinutes(-1), detail.Summary.RequestedAt.AddMinutes(1)), token);
        Assert.HasCount(1, page.Items);
        Assert.AreEqual(detail.Summary.Id, page.Items[0].Id);
        Assert.AreEqual(detail.Summary.DownloadMbps, page.Items[0].DownloadMbps);
        Assert.AreEqual(detail.Summary.UploadMbps, page.Items[0].UploadMbps);
        Assert.HasCount(1, page.Trend);
        Assert.AreEqual(detail.Summary.Id, page.Trend[0].Id);

        SpeedRetentionCleanup cleanup = new(factory);
        Assert.AreEqual(0, await cleanup.RunAsync(token), "Freshly produced results remain within retention.");
        Assert.IsNotNull(await history.GetAsync(request.RunId.Value, token));
        // The result above was produced by the actual runner and controlled provider. Move its
        // stored timestamps across the retention boundary rather than waiting a year.
        DateTimeOffset expired = DateTimeOffset.UtcNow.AddDays(-366);
        await using (NetworkDbContext db = factory.CreateDbContext())
            await db.SpeedRuns.Where(x => x.Id == request.RunId.Value).ExecuteUpdateAsync(update => update
                .SetProperty(x => x.RequestedAt, expired).SetProperty(x => x.StartedAt, expired)
                .SetProperty(x => x.CompletedAt, expired.AddMinutes(1)), token);
        Assert.AreEqual(1, await cleanup.RunAsync(token));
        Assert.IsNull(await history.GetAsync(request.RunId.Value, token));
        SpeedHistoryPage expiredPage = await history.QueryAsync(new(expired.AddMinutes(-1), expired.AddMinutes(1)), token);
        Assert.IsEmpty(expiredPage.Items);
    });

    private sealed class FixedProbe(SpeedMeasurement result) : ISpeedProbe
    {
        public Task<SpeedMeasurement> MeasureAsync(SpeedLease lease, CancellationToken token) => Task.FromResult(result);
    }
    private sealed class WaitingProbe : ISpeedProbe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SpeedMeasurement> MeasureAsync(SpeedLease lease, CancellationToken token)
        {
            Started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new(SpeedTestState.Cancelled, DownloadMbps: 8, DiagnosticCode: "cancelled");
            }
            throw new InvalidOperationException("The probe should only stop through cancellation.");
        }
    }
    private Task WithDatabase(Func<Factory, CancellationToken, Task> action, bool snapshotReads = false)
    {
        Task RunAsync(SqlTestDatabase database, CancellationToken token) => RunTest(database.ConnectionString, token, false, action);
        return snapshotReads
            ? ReusableNetworkDatabase.ExecuteSnapshotAsync(RunAsync, TestContext.CancellationToken)
            : ReusableNetworkDatabase.ExecuteAsync(RunAsync, TestContext.CancellationToken);
    }

    private Task WithIsolatedDatabase(Func<Factory, CancellationToken, Task> action) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), (database, token) => RunTest(database.ConnectionString, token, true, action), TestContext.CancellationToken);

    private static async Task RunTest(string connectionString, CancellationToken token, bool initializeSchema, Func<Factory, CancellationToken, Task> action)
    {
        Factory factory = new(new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(connectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options);
        if (initializeSchema)
        {
            DbContextOptions<ResourcesDbContext> resources = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(connectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using (ResourcesDbContext db = new(resources)) await db.Database.MigrateAsync(token);
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(connectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            await using (OperationsDbContext db = new(operations)) await db.Database.MigrateAsync(token);
            await using (NetworkDbContext db = factory.CreateDbContext()) await db.Database.MigrateAsync(token);
        }
        await action(factory, token);
    }
    private sealed class Factory(DbContextOptions<NetworkDbContext> options) : IDbContextFactory<NetworkDbContext>
    {
        public NetworkDbContext CreateDbContext() => new(options);
    }
}
