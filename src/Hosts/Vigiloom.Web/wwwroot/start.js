const connectionNotice = document.getElementById("components-reconnect-modal");
const retry = connectionNotice.querySelector("[data-reconnect]");

document.addEventListener("click", event => {
    for (const menu of document.querySelectorAll("details.navigation-select[open]")) {
        if (!menu.contains(event.target)) menu.open = false;
    }
    const button = event.target.closest("button");
    if (button?.hasAttribute("data-detail-open")) button.nextElementSibling.showModal();
    if (button?.hasAttribute("data-detail-close")) button.closest("dialog").close();
});

// Tab changes and filters can replace an editor with pending changes.
function guardEditorNavigation(event) {
    const dialog = event.target.closest("[data-workspace-dialog]");
    const form = dialog?.querySelector(":is(.group-editor, .tabbed-editor) form[method=post]");
    if (!form || event.target === form) return;
    const changed = [...form.querySelectorAll("input:not([type=hidden]):enabled, textarea")].some(field => {
        if (field.type === "checkbox" || field.type === "radio") return field.checked !== field.defaultChecked;
        if (field.closest("[data-initial-entries]")) return false;
        return field.value !== field.defaultValue;
    });
    // Interactive lists can replace the server-rendered inputs, including their default values.
    const listChanged = [...form.querySelectorAll("[data-initial-entries]")].some(list =>
        [...list.querySelectorAll("input")].map(field => field.value.trim()).filter(Boolean).join("\n") !== list.dataset.initialEntries);
    const unitChanged = [...form.querySelectorAll("select:enabled")].some(field =>
        field.selectedIndex !== Math.max(0, [...field.options].findIndex(option => option.defaultSelected)));
    if (!changed && !listChanged && !unitChanged) return;
    event.preventDefault();
    const warning = dialog.querySelector("[data-unsaved]");
    warning.hidden = false;
    warning.focus();
}

document.addEventListener("click", event => {
    if (event.target.closest("a[href]:not([data-reset-group], [data-discard-changes])")) guardEditorNavigation(event);
}, true);
document.addEventListener("submit", guardEditorNavigation, true);
document.addEventListener("reset", event => {
    const warning = event.target.closest(".group-editor, .tabbed-editor")?.querySelector("[data-unsaved]");
    if (warning) warning.hidden = true;
});

function syncHealthUrl(mode) {
    const endpoint = mode.form.elements.namedItem("Input.Endpoint");
    endpoint.disabled = mode.value === "Push";
    endpoint.closest("label").hidden = endpoint.disabled;
}

document.addEventListener("change", event => {
    if (event.target.matches("[data-health-mode]")) syncHealthUrl(event.target);
});

function openWorkspaceDialog() {
    const dialog = document.querySelector("[data-workspace-dialog]:not([inert] *)");
    if (!dialog) return;
    const mode = dialog.querySelector("[data-health-mode]");
    if (mode) syncHealthUrl(mode);
    if (!dialog.open) dialog.showModal();
    dialog.querySelector("[data-device-preview], textarea[data-copy-source]")?.focus();
}

document.addEventListener("input", event => {
    const form = event.target.closest(".device-editor");
    form?.querySelector("[data-device-preview]")?.remove();
});

document.addEventListener("cancel", event => {
    if (!(event.target instanceof HTMLDialogElement) || !event.target.matches("[data-workspace-dialog]")) return;
    event.preventDefault();
    event.target.querySelector("[data-dialog-close]").click();
}, true);

document.addEventListener("keydown", event => {
    if (event.key !== "Escape") return;
    const menu = event.target.closest("details.navigation-select[open]");
    if (!menu) return;
    event.preventDefault();
    menu.open = false;
    menu.querySelector("summary").focus();
});

connectionNotice.addEventListener("components-reconnect-state-changed", ({ detail }) => {
    if (detail.state === "hide") {
        connectionNotice.close();
        return;
    }

    if (detail.state === "rejected") {
        window.location.reload();
        return;
    }

    if (detail.state === "show" || detail.state === "failed") {
        retry.hidden = detail.state !== "failed";
        if (!connectionNotice.open) {
            connectionNotice.showModal();
        }
    }
});

connectionNotice.addEventListener("cancel", event => event.preventDefault());
retry.addEventListener("click", async () => {
    retry.disabled = true;
    try {
        if (!await Blazor.reconnect()) {
            window.location.reload();
        }
    } catch {
        // The connection remains unavailable. Leave the retry control available.
    } finally {
        retry.disabled = false;
    }
});

async function copyText(source) {
    const field = source instanceof HTMLTextAreaElement;
    if (navigator.clipboard?.writeText) {
        try {
            await navigator.clipboard.writeText(field ? source.value : source.textContent);
            return true;
        } catch {
            // The browser may only support copying the user's current selection.
        }
    }

    // HTTP on a LAN has no Clipboard API. Keep the selection for manual copy on failure.
    if (!source.isConnected) return false;
    if (field) {
        source.focus();
        source.select();
    } else {
        const selection = window.getSelection();
        if (!selection) return false;
        selection.selectAllChildren(source);
    }
    try {
        if (!document.execCommand?.("copy")) return false;
    } catch {
        return false;
    }
    if (!field) window.getSelection()?.removeAllRanges();
    return true;
}

document.addEventListener("click", async ({ target }) => {
    const button = target instanceof Element ? target.closest("[data-copy-code]") : null;
    if (!button) return;
    const block = button.closest("[data-copy-block]");
    const source = block?.querySelector("code, textarea[data-copy-source]");
    const feedback = block?.querySelector("[data-copy-feedback]");
    if (!source || !feedback) return;
    feedback.textContent = "";
    const copied = await copyText(source);
    feedback.textContent = copied ? feedback.dataset.success : feedback.dataset.manual;
});

window.vigiloomSession = async () => {
    const response = await fetch("/api/v1/workspace/session", {
        credentials: "same-origin", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000)
    });
    if (response.status === 401 || response.status === 403) return null;
    if (!response.ok) throw new Error("Session check failed");
    return response.text();
};

openWorkspaceDialog();
const workspaceStarted = Blazor.start({ webAssembly: { applicationCulture: document.documentElement.lang } })
    .then(() => {
        Blazor.addEventListener("enhancedload", openWorkspaceDialog);
        let source, pending, progress, opener;
        function rememberSource(element) {
            source = element;
            setTimeout(() => { source = null; }, 0);
        }
        document.addEventListener("click", event => {
            const link = event.target.closest("a[href]");
            if (link) rememberSource(link);
        }, true);
        document.addEventListener("submit", event => rememberSource(event.submitter), true);
        function endNavigation() {
            pending?.removeAttribute("aria-busy");
            if (progress) progress.hidden = true;
            pending = progress = null;
        }
        Blazor.addEventListener("enhancednavigationstart", () => {
            endNavigation();
            if (document.documentElement.hasAttribute("data-live-refresh") && !source) return;
            pending = source;
            if (!document.querySelector("[data-workspace-dialog][open]"))
                opener = pending?.closest("main a[href]")?.getAttribute("href");
            pending?.setAttribute("aria-busy", "true");
            progress = document.querySelector("dialog[open] > .navigation-progress") ?? document.querySelector("body > .navigation-progress");
            if (progress) progress.hidden = false;
        });
        Blazor.addEventListener("enhancednavigationend", () => {
            const closing = pending?.hasAttribute("data-dialog-close");
            endNavigation();
            if (document.querySelector("[data-workspace-dialog]")) return;
            const link = closing && opener ? document.querySelector(`main a[href="${CSS.escape(opener)}"]`) : null;
            opener = null;
            if (link) link.focus();
            else if (closing && document.activeElement === document.body)
                document.querySelector("main h1")?.focus();
            else if (document.activeElement === document.body && !location.hash)
                document.querySelector("main.application-workspace h1")?.focus({ preventScroll: true });
        });
    });
