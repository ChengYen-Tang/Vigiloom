// Only fetch descriptive text when the native details dialog is opened.
document.addEventListener("click", event => {
    const button = event.target.closest("[data-detail-open]");
    const dialog = button?.nextElementSibling;
    const panel = dialog?.querySelector("[data-advisory-url]");
    if (panel && dialog.open) loadAdvisory(dialog, panel);
});

async function loadAdvisory(dialog, panel) {
    const controller = new AbortController();
    const cancel = () => controller.abort();
    const deadline = setTimeout(cancel, 30000);
    dialog.addEventListener("close", cancel, { once: true });
    const loading = panel.querySelector("[data-loading]");
    const error = panel.querySelector("[data-error]");
    error.hidden = true;
    loading.hidden = false;
    try {
        const response = await fetch(panel.dataset.advisoryUrl, {
            signal: controller.signal, credentials: "same-origin", mode: "same-origin", redirect: "error"
        });
        if (!response.ok) throw new Error();
        const item = await response.json();
        if (controller.signal.aborted || !dialog.open) return;
        if (item.advisoryId !== panel.dataset.advisory) throw new Error();
        for (const element of panel.querySelectorAll("[data-field]")) {
            const value = item[element.dataset.field];
            element.textContent = value ?? "";
            element.hidden = !value;
        }
        const score = panel.querySelector("[data-score]");
        if (score && Number.isFinite(item.cvss)) score.textContent = item.cvss.toFixed(1);
        panel.querySelector("[data-empty]").hidden = !!item.description;
        panel.querySelector("[data-imported]").hidden = !item.imported;
        panel.querySelector("[data-guidance]").hidden = !item.action;
        delete panel.dataset.advisoryUrl;
    } catch {
        if (dialog.open) error.hidden = false;
    } finally {
        clearTimeout(deadline);
        loading.hidden = true;
        dialog.removeEventListener("close", cancel);
    }
}
