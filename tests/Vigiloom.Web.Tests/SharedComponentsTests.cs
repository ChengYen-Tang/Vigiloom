using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Vigiloom.Web.Client.Components;
using Vigiloom.Web.Components.Devices;
using Vigiloom.Web.Components.Layout;
using Vizor.ECharts;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class SharedComponentsTests
{
    [TestMethod]
    [DataRow("en", "No data")]
    [DataRow("zh-Hant", "無資料")]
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
    [DataRow("zh-Hant", "以表格查看資料", "無資料")]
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
    public void TimeSeriesUsesActualUnevenTimestampsAndDoesNotConnectMissingSamples()
    {
        DateTimeOffset start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        TimeSeriesPoint[] points = [new(start, 1, 2), new(start.AddMinutes(1), null, null), new(start.AddHours(12), 3, 4)];
        System.Reflection.MethodInfo? build = typeof(TimeSeriesChart).GetMethod("CreateOptions", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(build);
        ChartOptions options = (ChartOptions)build.Invoke(null, [points, "Download", "Upload", "#c6b8ff", "#a2c5ff", true, true])!;
        Assert.AreEqual(AxisType.Time, options.XAxis!.Type);
        Assert.HasCount(2, options.Series!);
        foreach (LineSeries series in options.Series!.Cast<LineSeries>())
        {
            Assert.IsFalse(series.ConnectNulls ?? true);
            object?[][] values = (object?[][])series.Data!;
            Assert.AreEqual(60_000L, (long)values[1][0]! - (long)values[0][0]!);
            Assert.AreEqual(43_140_000L, (long)values[2][0]! - (long)values[1][0]!);
            Assert.IsNull(values[1][1]);
        }
    }

    private static async Task<string> RenderAsync<TComponent>(Dictionary<string, object?> parameters) where TComponent : IComponent
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddLocalization();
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
