using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Vigiloom.Web.Client.Components;

internal sealed class TimeSeriesInterop(IJSRuntime js) : IAsyncDisposable
{
    private const string ModulePath = "./Components/TimeSeriesChart.razor.js";
    private const string Draw = "draw";
    private Task<IJSObjectReference>? module;
    private bool disposed;

    public async ValueTask DrawAsync(ElementReference plot, IReadOnlyList<TimeSeriesPoint> points, string? label,
        string? comparisonLabel, string color, string comparisonColor, bool symbols, bool legend)
    {
        try
        {
            module ??= js.InvokeAsync<IJSObjectReference>("import", ModulePath).AsTask();
            IJSObjectReference charts = await module;
            if (disposed) return;
            long[] times = new long[points.Count];
            double?[] values = new double?[points.Count];
            double?[]? comparison = comparisonLabel is null ? null : new double?[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                TimeSeriesPoint point = points[i];
                times[i] = point.Time.ToUnixTimeMilliseconds();
                values[i] = point.Value;
                if (comparison is not null) comparison[i] = point.ComparisonValue;
            }
            await charts.InvokeVoidAsync(Draw, plot, times, values, comparison, label, comparisonLabel, color, comparisonColor, symbols, legend);
        }
        catch (JSDisconnectedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        if (module is null) return;
        try { await (await module).DisposeAsync(); }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
    }
}
