using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class MicrosoftCatalogRelationsTests(TestContext context)
{
    [TestMethod]
    public void PartialRetryUsesAttemptTimeWithoutExtendingCatalogEvidence()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset oldHit = now.AddHours(-10);
        Assert.IsTrue(WindowsReassessment.CanReuseCatalog(false, oldHit, now.AddMinutes(-5), now));
        Assert.IsFalse(WindowsReassessment.CanReuseCatalog(false, oldHit, now.AddMinutes(-15), now));
        Assert.IsFalse(WindowsReassessment.CanReuseCatalog(true, now.AddDays(-1), now, now));
        Assert.IsTrue(WindowsReassessment.CanReuseCatalog(true, oldHit, now, now));
    }

    [TestMethod]
    [DataRow("2023-10 Cumulative Update for Microsoft server operating system version 21H2 for x64-based Systems (KB5031364)", true)]
    [DataRow("2023-10 Cumulative Update for Microsoft server operating system, version 22H2 for x64-based Systems (KB5031364)", false)]
    [DataRow("2023-10 Cumulative Update for Microsoft server operating system version 21H2 for ARM64-based Systems (KB5031364)", false)]
    [DataRow("Security Update for Microsoft server operating system version 21H2 for x64-based Systems (KB5031364)", false)]
    [DataRow("2023-10 Cumulative Update for Microsoft server operating system version 21H2 for x64-based Systems (KB5031364) extra", false)]
    public void TryTitleKb_RequiresTheSupportedProductArchitectureAndExactKb(string title, bool expected)
    {
        Assert.AreEqual(expected, MicrosoftCatalogRelations.TryTitleKb(title, out string? kb));
        if (expected) Assert.AreEqual("5031364", kb);
    }

    [TestMethod]
    [DataRow("Windows 11 Version 26H2 for x64-based Systems", "2026-11 Cumulative Update for Windows 11, version 26H2 for x64-based Systems (KB5132061) (26300.9974)", "5132061")]
    [DataRow("Windows Server 2016", "2025-11 Cumulative Update for Windows Server 2016 for x64-based Systems (KB5068864)", "5068864")]
    [DataRow("Windows Server 2019", "2025-11 Cumulative Update for Windows Server 2019 for x64-based Systems (KB5068791)", "5068791")]
    [DataRow("Windows Server 2025", "2025-11 Cumulative Update for Microsoft server operating system version 24H2 for x64-based Systems (KB5068861) (26100.7171)", "5068861")]
    public void TryTitleKb_UsesTheCatalogTitleForEachProduct(string product, string title, string expected)
    {
        (string CatalogProduct, string TitleProduct)? scope = MicrosoftCatalogRelations.Scope(product);
        Assert.IsNotNull(scope);
        Assert.IsTrue(MicrosoftCatalogRelations.TryTitleKb(title, scope.Value.TitleProduct, out string? kb));
        Assert.AreEqual(expected, kb);
        Assert.IsFalse(MicrosoftCatalogRelations.TryTitleKb(title.Replace("x64-based", "ARM64-based", StringComparison.Ordinal), scope.Value.TitleProduct, out _));
    }

    [TestMethod]
    public async Task HostGuard_RejectsOtherDestinations()
    {
        using MicrosoftCatalogHostGuard guard = new() { InnerHandler = new FakeHandler() };
        using HttpClient client = new(guard);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://example.com/Search.aspx", context.CancellationToken));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://www.catalog.update.microsoft.com/Search.aspx", context.CancellationToken));
        using HttpResponseMessage response = await client.GetAsync("https://www.catalog.update.microsoft.com/Search.aspx?q=KB5031364", context.CancellationToken);
        Assert.IsTrue(response.IsSuccessStatusCode);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }
}
