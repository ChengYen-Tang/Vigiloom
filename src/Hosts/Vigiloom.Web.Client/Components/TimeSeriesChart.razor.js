export function options({ times, values, comparison, label, comparisonLabel, color, comparisonColor, symbols, legend }) {
    const line = (data, name, stroke, symbol) => {
        const isolated = [];
        const points = data.map((value, i) => {
            const coord = [times[i], value];
            // A lone sample cannot form a line segment on either side of a gap.
            if (!symbols && value != null && data[i - 1] == null && data[i + 1] == null)
                isolated.push({ coord });
            return coord;
        });
        const series = {
            type: "line", name, symbol, showSymbol: symbols, connectNulls: false,
            data: points, lineStyle: { color: stroke }, itemStyle: { color: stroke }
        };
        if (isolated.length)
            series.markPoint = { symbol, symbolSize: 7, silent: true, label: { show: false }, data: isolated };
        return series;
    };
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
