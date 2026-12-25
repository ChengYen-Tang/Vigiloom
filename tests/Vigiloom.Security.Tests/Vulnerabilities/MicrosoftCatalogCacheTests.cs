using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class MicrosoftCatalogCacheTests(TestContext context)
{
    [TestMethod]
    public async Task MixedCatalogKeepsOnlyVerifiedRelationsWithoutClaimingCompleteness()
    {
        const string product = "Windows Server 2019";
        CatalogRelationResult mixed = MicrosoftCatalogRelations.ReadRelations(product, "5143582", Guid.CreateVersion7(),
        [
            "Cumulative Update for Windows Server 2019 for x64-based Systems (KB5066586)",
            "Cumulative Update for Windows Server 2019 for ARM64-based Systems (KB1111111)",
            "Cumulative Update for Windows Server 2022 for x64-based Systems (KB2222222)",
            "Cumulative Update for Windows Server 2019 for x64-based Systems (KB5143582)"
        ]);
        using MicrosoftCatalogCache cache = new((_, _, _) => Task.FromResult(mixed), TimeProvider.System);
        CatalogBatchResult result = await cache.GetBatchAsync(product, ["5143582"], context.CancellationToken);
        Assert.IsFalse(result.Complete);
        Assert.AreEqual("5066586", result.Evidence.Single().SupersededKbs.Single());
    }

    [TestMethod]
    public async Task Cache_SharesProductDataAndBoundsRequestsAcrossBatches()
    {
        int calls = 0;
        using MicrosoftCatalogCache cache = new((product, kb, token) =>
        {
            calls++;
            return Task.FromResult(new CatalogRelationResult(CatalogRelationStatus.Ready, "db2ed84f-9b54-41f7-b056-eb5d42725946", ["5006699"]));
        }, TimeProvider.System);
        string[] kbs = Enumerable.Range(0, 10).Select(x => (5031300 + x).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        CatalogBatchResult first = await cache.GetBatchAsync("Windows Server 2022", kbs, context.CancellationToken);
        Assert.IsFalse(first.Complete);
        Assert.HasCount(8, first.Evidence);
        Assert.AreEqual(8, calls);
        CatalogBatchResult next = await cache.GetBatchAsync("Windows Server 2022 (Server Core installation)", kbs, context.CancellationToken);
        Assert.IsTrue(next.Complete);
        Assert.HasCount(10, next.Evidence);
        Assert.AreEqual(10, calls);
        Assert.IsTrue(next.Evidence.All(x => x.Product == "Windows Server 2022 (Server Core installation)"));
    }

    [TestMethod]
    public async Task Cache_FailuresDoNotBecomeEmptySuccessAndAreNotImmediatelyRetried()
    {
        int calls = 0;
        using MicrosoftCatalogCache cache = new((product, kb, token) =>
        {
            calls++;
            return Task.FromResult(new CatalogRelationResult(CatalogRelationStatus.Unavailable));
        }, TimeProvider.System);
        Assert.IsFalse((await cache.GetBatchAsync("Windows Server 2022", ["5031364"], context.CancellationToken)).Complete);
        Assert.IsFalse((await cache.GetBatchAsync("Windows Server 2022", ["5031364"], context.CancellationToken)).Complete);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task Cache_LimitsTotalRelationsAndReportsIncomplete()
    {
        string[] relations = Enumerable.Repeat("5006699", 5_001).ToArray();
        using MicrosoftCatalogCache cache = new((product, kb, token) => Task.FromResult(
            new CatalogRelationResult(CatalogRelationStatus.Ready, "db2ed84f-9b54-41f7-b056-eb5d42725946", relations)), TimeProvider.System);
        string[] kbs = Enumerable.Range(0, 11).Select(x => (5031300 + x).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        _ = await cache.GetBatchAsync("Windows Server 2022", kbs, context.CancellationToken);
        CatalogBatchResult result = await cache.GetBatchAsync("Windows Server 2022", kbs, context.CancellationToken);
        Assert.IsFalse(result.Complete);
        Assert.HasCount(9, result.Evidence);
    }

    [TestMethod]
    public async Task Cache_HitDoesNotWaitForAnotherHostsSlowFetch()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using MicrosoftCatalogCache cache = new(async (product, kb, token) =>
        {
            if (kb == "5031365") { started.SetResult(); await release.Task.WaitAsync(token); }
            return new CatalogRelationResult(CatalogRelationStatus.Ready, "db2ed84f-9b54-41f7-b056-eb5d42725946", ["5006699"]);
        }, TimeProvider.System);
        _ = await cache.GetBatchAsync("Windows Server 2022", ["5031364"], context.CancellationToken);
        Task<CatalogBatchResult> slow = cache.GetBatchAsync("Windows Server 2022", ["5031365"], context.CancellationToken);
        try
        {
            await started.Task.WaitAsync(context.CancellationToken);
            Task<CatalogBatchResult> hit = cache.GetBatchAsync("Windows Server 2022", ["5031364"], context.CancellationToken);
            Assert.IsTrue((await hit.WaitAsync(TimeSpan.FromSeconds(2), context.CancellationToken)).Complete);
        }
        finally { release.TrySetResult(); await slow; }
    }

    [TestMethod]
    public async Task Cache_TimeoutStillIncludesLaterHitsAndExcludesAmbiguousLookupsFromRecovery()
    {
        using MicrosoftCatalogCache cache = new(async (_, kb, token) =>
        {
            if (kb == "5031364") await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (kb == "5031365") return new CatalogRelationResult(CatalogRelationStatus.Ambiguous);
            return new CatalogRelationResult(CatalogRelationStatus.Ready, "db2ed84f-9b54-41f7-b056-eb5d42725946", ["5006699"]);
        }, TimeProvider.System, TimeSpan.FromMilliseconds(100));
        const string product = "Windows Server 2022";
        _ = await cache.GetBatchAsync(product, ["5031365", "5031366"], context.CancellationToken);
        CatalogBatchResult result = await cache.GetBatchAsync(product, ["5031364", "5031365", "5031366"], context.CancellationToken);
        Assert.IsFalse(result.Complete);
        Assert.AreEqual("5031366", result.Evidence.Single().InstalledKb);
        Assert.AreEqual("5031364", result.Unavailable.Single());
    }

    [TestMethod]
    public async Task Cache_TimedOutFetchDoesNotStarveLaterKbs()
    {
        List<string> calls = new();
        TestClock? clock = new(DateTimeOffset.UtcNow);
        using MicrosoftCatalogCache cache = new(async (product, kb, token) =>
        {
            calls.Add(kb);
            if (kb == "5031364") await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new CatalogRelationResult(CatalogRelationStatus.Ready, "db2ed84f-9b54-41f7-b056-eb5d42725946", ["5006699"]);
        }, clock, TimeSpan.FromMilliseconds(100));
        string[] kbs = ["5031364", "5031365"];
        Assert.IsFalse((await cache.GetBatchAsync("Windows Server 2022", kbs, context.CancellationToken)).Complete);
        CatalogBatchResult duringBackoff = await cache.GetBatchAsync("Windows Server 2022", ["5031366"], context.CancellationToken);
        Assert.IsFalse(duringBackoff.Complete);
        Assert.HasCount(1, calls);
        clock.Now = clock.Now.AddMinutes(16);
        CatalogBatchResult retry = await cache.GetBatchAsync("Windows Server 2022", kbs, context.CancellationToken);
        Assert.IsFalse(retry.Complete);
        Assert.HasCount(1, retry.Evidence);
        Assert.AreSequenceEqual(kbs, calls);
    }

    [TestMethod]
    public async Task Cache_RunBudgetLimitsMissesAcrossHostsButStillServesHits()
    {
        int calls = 0;
        using MicrosoftCatalogCache cache = new((_, _, _) =>
        {
            calls++;
            return Task.FromResult(new CatalogRelationResult(CatalogRelationStatus.Ready, "db2ed84f-9b54-41f7-b056-eb5d42725946", ["5006699"]));
        }, TimeProvider.System);
        CatalogRunBudget budget = new();
        string[] kbs = Enumerable.Range(0, 8).Select(x => (5031300 + x).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.IsTrue((await cache.GetBatchAsync("Windows Server 2022", kbs, context.CancellationToken, budget)).Complete);
        Assert.IsTrue(budget.Exhausted);
        Assert.IsFalse((await cache.GetBatchAsync("Windows Server 2022", ["5031366"], context.CancellationToken, budget)).Complete);
        Assert.IsTrue((await cache.GetBatchAsync("Windows Server 2022", [kbs[0]], context.CancellationToken, budget)).Complete);
        Assert.AreEqual(8, calls);
    }

    [TestMethod]
    public async Task Cache_UnsupportedProductDoesNotConsumeOtherHostsBudget()
    {
        using MicrosoftCatalogCache cache = new((_, _, _) => throw new InvalidOperationException("Unexpected lookup."), TimeProvider.System);
        CatalogRunBudget budget = new();
        CatalogBatchResult result = await cache.GetBatchAsync("Windows Server 2022, 23H2 Edition", ["5031364"], context.CancellationToken, budget);
        Assert.IsFalse(result.Complete);
        Assert.IsEmpty(result.Evidence);
        Assert.IsFalse(budget.Exhausted);
    }

    [TestMethod]
    [DataRow("Windows Server 2016")]
    [DataRow("Windows Server 2019")]
    [DataRow("Windows Server 2025")]
    public async Task Cache_CoreSharesOnlyItsOwnServerRelease(string product)
    {
        int calls = 0;
        using MicrosoftCatalogCache cache = new((_, _, _) =>
        {
            calls++;
            return Task.FromResult(new CatalogRelationResult(CatalogRelationStatus.Ready, "db2ed84f-9b54-41f7-b056-eb5d42725946", ["5006699"]));
        }, TimeProvider.System);
        Assert.IsTrue((await cache.GetBatchAsync(product, ["5031364"], context.CancellationToken)).Complete);
        CatalogBatchResult core = await cache.GetBatchAsync(product + " (Server Core installation)", ["5031364"], context.CancellationToken);
        Assert.IsTrue(core.Complete);
        Assert.AreEqual(product + " (Server Core installation)", core.Evidence.Single().Product);
        Assert.AreEqual(1, calls);
        _ = await cache.GetBatchAsync("Windows Server 2022", ["5031364"], context.CancellationToken);
        Assert.AreEqual(2, calls);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
