using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor.Services;
using Vigiloom.Web.Client.Components;
using Vigiloom.Web.Client.Components.PublicStatus;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Web.Client.Components.Workspace;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class SharedComponentsTests
{
    [TestMethod]
    [DataRow("en", "Offline", "Total: 1 · Need attention: 1")]
    [DataRow("zh-Hant", "離線", "共 1 筆 · 1 筆需要留意")]
    [DataRow("zh-Hans", "离线", "共 1 项 · 1 项需要注意")]
    public async Task WorkspaceSummary_LocalizesStateAndPreservesNames(string culture, string state, string count)
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new(culture);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var section = new WorkspaceSection(1, 1, [new(Guid.CreateVersion7(), "Custom server", "server.example", "離線", null, 0)]);
                var panel = await renderer.RenderComponentAsync<WorkspaceSectionPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(WorkspaceSectionPanel.Section)] = section, [nameof(WorkspaceSectionPanel.Title)] = "Custom title",
                    [nameof(WorkspaceSectionPanel.HeadingId)] = "heading", [nameof(WorkspaceSectionPanel.TimeLabel)] = "Last"
                }));
                var html = System.Net.WebUtility.HtmlDecode(panel.ToHtmlString());
                Assert.Contains("Custom server", html);
                Assert.Contains("server.example", html);
                Assert.Contains(state, html);
                Assert.Contains(count, html);
            });
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    [DataRow("en", "No measurements yet")]
    [DataRow("zh-Hant", "尚無量測資料")]
    [DataRow("zh-Hans", "暂无测量数据")]
    public async Task PingBadge_UsesSelectedLanguage(string culture, string expected)
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new(culture);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            services.AddMudServices();
            services.AddSingleton<IJSRuntime, UnavailableJavaScript>();
            services.AddSingleton<NavigationManager, TestNavigationManager>();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var badge = await renderer.RenderComponentAsync<PingStatusBadge>(ParameterView.Empty);
                Assert.Contains(expected, System.Net.WebUtility.HtmlDecode(badge.ToHtmlString()));
            });
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    [DataRow("2026-11-01T00:00:00+00:00", 24, "2026-11-01T00:00:00+00:00", 1, 1)]
    [DataRow("2026-11-01T23:00:00+00:00", 2, "2026-11-02T00:00:00+00:00", 2, 2)]
    [DataRow("2026-01-01T12:00:00+00:00", 2160, "2026-04-01T00:00:00+00:00", 91, 91)]
    public async Task ServiceHistory_AlignsPublishedDaysToTheUtcQueryWindow(string startText, int hours, string dayText, int columns, int position)
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new("zh-Hant");
        try
        {
            var start = DateTimeOffset.Parse(startText, System.Globalization.CultureInfo.InvariantCulture);
            var day = DateTimeOffset.Parse(dayText, System.Globalization.CultureInfo.InvariantCulture);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var rendered = await renderer.RenderComponentAsync<ServiceHistoryStrip>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(ServiceHistoryStrip.From)] = start,
                    [nameof(ServiceHistoryStrip.To)] = start.AddHours(hours),
                    [nameof(ServiceHistoryStrip.Days)] = new[] { new PublicHealthDay(day, day.AddMinutes(30), "Unknown", null, 0) }
                }));
                var html = System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
                Assert.Contains($"grid-template-columns: repeat({columns}, minmax(24px, 1fr))", html);
                Assert.Contains($"grid-column: {position}", html);
                Assert.Contains("未知或無資料", html);
                Assert.Contains("資料涵蓋率", html);
            });
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    [DataRow("en", "Operational", "No public devices to display.")]
    [DataRow("zh-Hant", "正常", "目前沒有可顯示的公開設備。")]
    [DataRow("zh-Hans", "正常", "目前没有可显示的公开设备。")]
    public async Task PublicStatusComponents_UseSelectedCulture(string culture, string state, string empty)
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new(culture);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var badge = await renderer.RenderComponentAsync<StatusLabel>(ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(StatusLabel.State)] = "Healthy" }));
                Assert.Contains(state, System.Net.WebUtility.HtmlDecode(badge.ToHtmlString()));
                var devices = await renderer.RenderComponentAsync<DeviceSection>(ParameterView.Empty);
                Assert.Contains(empty, System.Net.WebUtility.HtmlDecode(devices.ToHtmlString()));
            });
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    [DataRow("en", "View data as a table", "No data")]
    [DataRow("zh-Hant", "以表格查看資料", "無資料")]
    [DataRow("zh-Hans", "以表格查看数据", "无数据")]
    public async Task TimeSeries_UsesSelectedLanguageForMissingSamples(string culture, string tableLabel, string missingLabel)
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new(culture);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddLocalization();
            services.AddMudServices();
            services.AddSingleton<IJSRuntime, UnavailableJavaScript>();
            services.AddSingleton<NavigationManager, TestNavigationManager>();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var chart = await renderer.RenderComponentAsync<TimeSeriesChart>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(TimeSeriesChart.Title)] = "Custom device",
                    [nameof(TimeSeriesChart.Points)] = new[] { new TimeSeriesPoint(DateTimeOffset.UtcNow, null) }
                }));
                var html = System.Net.WebUtility.HtmlDecode(chart.ToHtmlString());
                Assert.Contains("Custom device", html);
                Assert.Contains(tableLabel, html);
                Assert.Contains(missingLabel, html);
            });
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    public void TimeSeries_UsesActualUnevenTimestampsAndDoesNotConnectMissingSamples()
    {
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        TimeSeriesPoint[] points = [
            new(start, 1), new(start.AddMinutes(1), null), new(start.AddHours(12), 3)
        ];
        var build = typeof(TimeSeriesChart).GetMethod("CreateOptions", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(build);
        var options = (Vizor.ECharts.ChartOptions)build.Invoke(null, [points, null, null])!;
        Assert.AreEqual(Vizor.ECharts.AxisType.Time, options.XAxis!.Type);
        var series = (Vizor.ECharts.LineSeries)options.Series![0];
        Assert.IsFalse(series.ConnectNulls ?? true);
        var values = (object?[][])series.Data!;
        Assert.AreEqual(60_000L, (long)values[1][0]! - (long)values[0][0]!);
        Assert.AreEqual(43_140_000L, (long)values[2][0]! - (long)values[1][0]!);
        Assert.IsNull(values[1][1]);
    }

    [TestMethod]
    public async Task Components_PrerenderWithoutJavaScript_AndPreserveMissingSamples()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new("zh-Hant");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMudServices();
            services.AddLocalization();
            services.AddSingleton<IJSRuntime, UnavailableJavaScript>();
            services.AddSingleton<NavigationManager, TestNavigationManager>();
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var badge = await renderer.RenderComponentAsync<StatusBadge>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(StatusBadge.Text)] = "資料過期", [nameof(StatusBadge.Tone)] = StatusTone.Warning
                }));
                Assert.Contains("資料過期", System.Net.WebUtility.HtmlDecode(badge.ToHtmlString()));
                var timestamp = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
                var chart = await renderer.RenderComponentAsync<TimeSeriesChart>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(TimeSeriesChart.Title)] = "延遲", [nameof(TimeSeriesChart.Unit)] = "ms",
                    [nameof(TimeSeriesChart.Points)] = new[] { new TimeSeriesPoint(timestamp, 12), new TimeSeriesPoint(timestamp.AddMinutes(1), null) }
                }));
                var html = System.Net.WebUtility.HtmlDecode(chart.ToHtmlString());
                Assert.Contains("以表格查看資料", html);
                Assert.Contains("無資料", html);
                Assert.Contains("2026-11-01", html);
            });
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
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
