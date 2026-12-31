using Vigiloom.Infrastructure.Clients.Overview;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Web.Workspace;
using Vigiloom.Web.Client.Components;
using Vigiloom.Web.Components.Applications;
using Vigiloom.Web.Components.Devices;
using Vigiloom.Web.Components.Layout;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class SharedComponentsTests
{
    [TestMethod]
    [DataRow("en", "Dependencies", "Timeout")]
    [DataRow("zh-TW", "依賴項目", "逾時")]
    [DataRow("zh-Hans", "依赖项", "超时")]
    public async Task DependencyDetailsShowInstanceResults(string culture, string label, string timeout)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            DependencyCheck[] checks = [new(ServiceDependency.Database, true, 12, false), new(ServiceDependency.Garnet, false, 3000, true)];
            string html = await RenderAsync<DependencyDetails>(new()
            {
                [nameof(DependencyDetails.Checks)] = checks,
                [nameof(DependencyDetails.CheckedAt)] = DateTimeOffset.UnixEpoch
            });
            Assert.Contains($"{label} · 1/2", html);
            Assert.Contains("SQL Server", html);
            Assert.Contains("12 ms", html);
            Assert.Contains("Garnet", html);
            Assert.Contains(timeout, html);
            Assert.Contains("3000 ms", html);
            string stale = await RenderAsync<DependencyDetails>(new()
            {
                [nameof(DependencyDetails.Checks)] = checks,
                [nameof(DependencyDetails.CheckedAt)] = DateTimeOffset.UnixEpoch,
                [nameof(DependencyDetails.Stale)] = true
            });
            Assert.Contains(culture switch { "en" => "Heartbeat expired", "zh-TW" => "心跳逾時", _ => "心跳超时" }, stale);
            Assert.DoesNotContain("1/2", stale);
            Assert.DoesNotContain("class=\"good\"", stale);
            Assert.Contains("SQL Server", stale);
            Assert.Contains(timeout, stale);
            Assert.Contains("UTC", stale);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    public void FullApplicationPageKeepsInactiveServicesOutOfAttentionCounts()
    {
        PublicHealthOverview healthy = new(new(ServiceHealthState.Healthy, 1, 0), null, false);
        WorkspaceSection counts = WorkspaceOverviewReader.SummarizeApplications([
            healthy,
            healthy with { CollectionStopped = true },
            new(new(ServiceHealthState.Unknown, 0, 0, ServiceHealthUnknownReason.Disabled), null, false),
            new(new(ServiceHealthState.Unknown, 0, 0, ServiceHealthUnknownReason.Waiting), null, false),
            new(new(ServiceHealthState.Degraded, 2, 0), null, false),
            new(new(ServiceHealthState.Unhealthy, 1, 0), null, false)
        ]);
        Assert.AreEqual(6, counts.Total);
        Assert.AreEqual(1, counts.Healthy);
        Assert.AreEqual(2, counts.Affected);
        Assert.AreEqual(3, counts.Attention);
    }

    [TestMethod]
    [DataRow("en", "No data")]
    [DataRow("zh-TW", "無資料")]
    [DataRow("zh-Hans", "无数据")]
    public void PingLabelUsesSelectedCulture(string culture, string expected)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.AreEqual(expected, DeviceList.PingLabel(null, true));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    public async Task HealthCardShowsKnownHealthyCount()
    {
        string html = await RenderAsync<StatCard>(new Dictionary<string, object?>
        {
            [nameof(StatCard.Title)] = "Healthy services",
            [nameof(StatCard.Value)] = "2 / 4",
            [nameof(StatCard.Tone)] = "good"
        });
        Assert.Contains("Healthy services", html);
        Assert.Contains("2 / 4", html);
    }

    [TestMethod]
    [DataRow("en", "View data as a table", "No data")]
    [DataRow("zh-TW", "以表格查看資料", "無資料")]
    [DataRow("zh-Hans", "以表格查看数据", "无数据")]
    public async Task TimeSeriesShowsBothDirectionsAndPreservesMissingSamples(string culture, string tableLabel, string missingLabel)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            DateTimeOffset start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
            TimeSeriesPoint[] points = [new(start, 12, 25), new(start.AddMinutes(1), null, null)];
            string html = await RenderAsync<TimeSeriesChart>(new Dictionary<string, object?>
            {
                [nameof(TimeSeriesChart.Title)] = "Network speed",
                [nameof(TimeSeriesChart.Unit)] = "Mbps",
                [nameof(TimeSeriesChart.Points)] = points,
                [nameof(TimeSeriesChart.ValueLabel)] = "Down",
                [nameof(TimeSeriesChart.ComparisonLabel)] = "Up"
            });
            Assert.Contains("Network speed", html);
            Assert.Contains(tableLabel, html);
            Assert.Contains(missingLabel, html);
            Assert.Contains("Down Mbps", html);
            Assert.Contains("Up Mbps", html);
            Assert.Contains("2026-11-01", html);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    public async Task MissingSamplesDoNotMountAnEmptyChart()
    {
        string html = await RenderAsync<TimeSeriesChart>(new Dictionary<string, object?>
        {
            [nameof(TimeSeriesChart.Title)] = "Network speed",
            [nameof(TimeSeriesChart.Points)] = new TimeSeriesPoint[] { new(DateTimeOffset.UnixEpoch, null, null) }
        });
        Assert.DoesNotContain("vigiloom-chart", html);
        Assert.DoesNotContain("<table", html);
    }

    private static async Task<string> RenderAsync<TComponent>(Dictionary<string, object?> parameters) where TComponent : IComponent
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton(new Vigiloom.Web.Client.Services.BrowserTime(TimeZoneInfo.Utc));
        services.AddSingleton<IJSRuntime, UnavailableJavaScript>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            WebUtility.HtmlDecode((await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters))).ToHtmlString()));
    }

    private sealed class UnavailableJavaScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new InvalidOperationException("JavaScript is unavailable while prerendering.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new InvalidOperationException("JavaScript is unavailable while prerendering.");
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://localhost/", "https://localhost/");
        protected override void NavigateToCore(string uri, bool forceLoad) => throw new NotSupportedException();
    }
}
