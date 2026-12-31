// The chart belongs to its DOM host, even when enhanced navigation replaces it after a disconnect.
class TimeSeriesHost extends HTMLElement {
    #chart;
    #resize = new ResizeObserver(() => {
        if (this.#chart && this.clientWidth &&
            (this.clientWidth !== this.#chart.getWidth() || this.clientHeight !== this.#chart.getHeight()))
            this.#chart.resize();
    });

    render(plot, options) {
        if (!this.#chart) {
            this.#chart = echarts.init(plot, null, { renderer: "svg" });
            this.#resize.observe(plot);
        }
        this.#chart.setOption(options, { notMerge: true });
    }

    disconnectedCallback() {
        this.#resize.disconnect();
        this.#chart?.dispose();
        this.#chart = null;
    }
}

customElements.define("vigiloom-chart", TimeSeriesHost);

export function draw(plot, times, values, comparison, label, comparisonLabel, color, comparisonColor, symbols, legend) {
    if (!plot?.isConnected) return;
    const line = (data, name, stroke, symbol) => ({
        type: "line", name, symbol, showSymbol: symbols, connectNulls: false,
        data: data.map((value, i) => [times[i], value]),
        lineStyle: { color: stroke }, itemStyle: { color: stroke }
    });
    const series = [line(values, label, color, "circle")];
    if (comparison) series.push(line(comparison, comparisonLabel, comparisonColor, "diamond"));
    const showLegend = comparison && legend;
    plot.parentElement.render(plot, {
        useUTC: false, darkMode: true, animation: false,
        xAxis: { type: "time", splitNumber: 4, axisLabel: { hideOverlap: true, color: "#aab3c9" } },
        yAxis: { type: "value", axisLabel: { color: "#aab3c9" }, splitLine: { lineStyle: { color: "#30384c" } } },
        grid: { left: 42, right: 22, top: showLegend ? 39 : 16, bottom: 32 },
        tooltip: { trigger: "axis" },
        legend: { show: !!showLegend, top: 0, type: "scroll", textStyle: { color: "#e6e8f1" }, pageTextStyle: { color: "#e6e8f1" } },
        series
    });
}
