(() => {
    const moduleUrl = new URL(document.currentScript.dataset.module, document.baseURI).href;
    class TimeSeriesHost extends HTMLElement {
        static observedAttributes = ["data-chart"];
        #chart;
        #frame;
        #resize = new ResizeObserver(() => {
            if (this.#chart && this.clientWidth &&
                (this.clientWidth !== this.#chart.getWidth() || this.clientHeight !== this.#chart.getHeight()))
                this.#chart.resize();
        });

        connectedCallback() { this.#schedule(); }
        attributeChangedCallback() { this.#schedule(); }

        #schedule() {
            // Wait for enhanced navigation to finish patching the surrounding markup.
            if (!this.isConnected || this.#frame) return;
            this.#frame = requestAnimationFrame(() => {
                this.#frame = null;
                this.#render();
            });
        }

        async #render() {
            const payload = this.dataset.chart;
            let data;
            try {
                data = JSON.parse(payload);
                const { options } = await import(moduleUrl);
                if (!this.isConnected || payload !== this.dataset.chart) return;
                this.parentElement.querySelector("[data-chart-fallback]").replaceChildren();
                if (!this.#chart) {
                    this.#chart = echarts.init(this.firstElementChild, null, { renderer: "svg" });
                    this.#resize.observe(this);
                }
                this.#chart.setOption(options(data), { notMerge: true });
            } catch {
                if (!this.isConnected || payload !== this.dataset.chart) return;
                this.#dispose();
                const fallback = this.closest("figure").querySelector("template[data-chart-error]").content.cloneNode(true);
                const body = fallback.querySelector("tbody");
                if (data && body) populateTable(body, data);
                this.parentElement.querySelector("[data-chart-fallback]").replaceChildren(fallback);
            }
        }

        #dispose() {
            this.#resize.disconnect();
            this.#chart?.dispose();
            this.#chart = null;
        }

        disconnectedCallback() {
            cancelAnimationFrame(this.#frame);
            this.#frame = null;
            this.#dispose();
        }
    }

    // Only materialize the extra rows if ECharts cannot load.
    function populateTable(body, { times, values, comparison }) {
        const format = new Intl.DateTimeFormat("sv-SE", {
            timeZone: body.dataset.zone, dateStyle: "short", timeStyle: "medium"
        });
        for (let i = 0; i < times.length; i++) {
            const row = body.insertRow();
            row.insertCell().textContent = format.format(times[i]);
            row.insertCell().textContent = values[i] ?? body.dataset.missing;
            if (comparison) row.insertCell().textContent = comparison[i] ?? body.dataset.missing;
        }
    }

    customElements.define("vigiloom-chart", TimeSeriesHost);
})();
