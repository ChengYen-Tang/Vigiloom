using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Client.Components;
using Vigiloom.Web.Components.Applications;

namespace Vigiloom.Web.Tests.Fixtures;

// Registered only by the isolated browser-test host, never by the product application.
internal sealed class ChartHarnessStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (context.Request.Path == "/__test/chart")
                await new RazorComponentResult<ChartHarness>().ExecuteAsync(context);
            else await nextMiddleware(context);
        });
        next(app);
    };
}

public sealed class ChartHarness : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.AddMarkupContent(0, """
            <!DOCTYPE html><html lang="zh-TW"><head><meta charset="utf-8"><base href="/">
            <link rel="stylesheet" href="/console.css"></head><body>
            """);
        builder.OpenComponent<TimeSeriesChart>(1);
        builder.AddAttribute(2, nameof(TimeSeriesChart.Title), "延遲");
        builder.AddAttribute(3, nameof(TimeSeriesChart.Unit), "ms");
        DateTimeOffset start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        ServiceStabilityBucket first = new(start, false, 1, 0, 10, false, false) { P95Milliseconds = 10 };
        ServiceStabilityBucket last = first with { Start = start.AddHours(12), MeanMilliseconds = 20, P95Milliseconds = 20 };
        builder.AddAttribute(4, nameof(TimeSeriesChart.Points), ApplicationWorkspace.ChartPoints([first, last]));
        builder.AddAttribute(5, nameof(TimeSeriesChart.ShowSymbols), false);
        builder.AddComponentRenderMode(new InteractiveAutoRenderMode());
        builder.CloseComponent();
        builder.AddMarkupContent(6, """
            <script src="/_content/Vizor.ECharts/js/vizor-echarts-bundle-min.js"></script>
            <script src="/charts.js" data-module="/Components/TimeSeriesChart.razor.js"></script>
            <script src="/_framework/blazor.web.js"></script></body></html>
            """);
    }
}
