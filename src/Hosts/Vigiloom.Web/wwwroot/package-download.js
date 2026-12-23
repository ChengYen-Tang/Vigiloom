// The browser receives progress only. Resources downloads and verifies the files.
document.addEventListener("submit", async event => {
    const form = event.target;
    if (form.matches("form[data-cache-installer]")) {
        const submit = form.querySelector("button");
        submit.disabled = true;
        submit.textContent = form.dataset.cacheInstaller;
        return;
    }
    if (!form.matches("form[data-download]") || !window.TextDecoderStream) return;
    event.preventDefault();
    if (form.ariaBusy === "true") return;
    const button = form.querySelector("button");
    const label = form.querySelector("output");
    const bar = form.querySelector("progress");
    const text = form.dataset;
    form.ariaBusy = "true";
    button.disabled = true;
    button.hidden = true;
    label.className = "";
    label.textContent = text.starting;
    bar.removeAttribute("value");
    bar.hidden = false;
    let result = "failed";
    try {
        const response = await fetch(form.action, {
            method: "POST", body: new FormData(form), headers: { Accept: "application/x-ndjson" }
        });
        if (!response.ok || !response.headers.get("content-type")?.startsWith("application/x-ndjson")) return;
        const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
        let pending = "";
        while (true) {
            const { done, value } = await reader.read();
            if (done) break;
            const lines = (pending + value).split("\n");
            pending = lines.pop();
            for (const line of lines) {
                const { phase, percent } = JSON.parse(line);
                if (phase === "package" || phase === "installer") {
                    bar.value = percent;
                    label.textContent = percent === 100 ? text.verifying : text[phase] + " " + percent + "%";
                } else if (phase === "done" || phase === "packageOnly") result = phase;
            }
        }
    } catch {
        // A lost connection has no verified completion. Leave this row retryable.
    } finally {
        form.ariaBusy = "false";
        bar.hidden = true;
        label.textContent = text[result];
        label.className = result === "done" ? "good" : "bad";
        if (result !== "done") {
            button.textContent = text.retry;
            button.disabled = false;
            button.hidden = false;
        }
    }
});
