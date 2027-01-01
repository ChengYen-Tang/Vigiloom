export function options({ times, values, comparison, label, comparisonLabel, color, comparisonColor, symbols, legend }) {
    const line = (data, name, stroke, symbol) => ({
        type: "line", name, symbol, showSymbol: symbols, connectNulls: false,
        data: data.map((value, i) => [times[i], value]),
        lineStyle: { color: stroke }, itemStyle: { color: stroke }
    });
    const series = [line(values, label, color, "circle")];
    if (comparison) series.push(line(comparison, comparisonLabel, comparisonColor, "diamond"));
    const showLegend = comparison && legend;
    return {
        useUTC: false, darkMode: true, animation: false,
        xAxis: { type: "time", splitNumber: 4, axisLabel: { hideOverlap: true, color: "#aab3c9" } },
        yAxis: { type: "value", axisLabel: { color: "#aab3c9" }, splitLine: { lineStyle: { color: "#30384c" } } },
        grid: { left: 42, right: 22, top: showLegend ? 39 : 16, bottom: 32 },
        tooltip: { trigger: "axis" },
        legend: { show: !!showLegend, top: 0, type: "scroll", textStyle: { color: "#e6e8f1" }, pageTextStyle: { color: "#e6e8f1" } },
        series
    };
}
