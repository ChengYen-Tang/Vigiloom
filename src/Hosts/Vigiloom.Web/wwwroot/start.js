const connectionNotice = document.getElementById("components-reconnect-modal");
const retry = connectionNotice.querySelector("[data-reconnect]");

const nestedDialogSelector = ".overlay [role=dialog]";

document.addEventListener("click", event => {
    for (const menu of document.querySelectorAll("details.navigation-select[open]")) {
        if (!menu.contains(event.target)) menu.open = false;
    }
    const button = event.target.closest("button");
    if (button?.hasAttribute("data-detail-open")) button.nextElementSibling.showModal();
    if (button?.hasAttribute("data-detail-close")) button.closest("dialog").close();
});

function openWorkspaceDialog() {
    const dialog = document.querySelector("[data-workspace-dialog]");
    if (!dialog) return;
    if (!dialog.open) dialog.showModal();
    const nested = dialog.querySelector(nestedDialogSelector);
    nested?.setAttribute("aria-modal", "true");
    nested?.querySelector("[data-dialog-close]")?.focus();
}

document.addEventListener("cancel", event => {
    if (!(event.target instanceof HTMLDialogElement) || !event.target.matches("[data-workspace-dialog]")) return;
    event.preventDefault();
    const nested = event.target.querySelector(nestedDialogSelector);
    const close = nested?.querySelector("a[data-dialog-close]") ?? event.target.querySelector("[data-dialog-close]");
    close?.click();
}, true);

document.addEventListener("keydown", event => {
    if (event.key === "Escape") {
        const menu = event.target.closest("details.navigation-select[open]");
        if (menu) {
            event.preventDefault();
            menu.open = false;
            menu.querySelector("summary").focus();
        }
        return;
    }
    if (event.key !== "Tab") return;
    const workspace = document.querySelector("[data-workspace-dialog][open]");
    const nested = workspace?.querySelector(nestedDialogSelector);
    if (!nested || connectionNotice.open) return;
    const controls = [...nested.querySelectorAll("a[href], button, input, select, textarea, summary, [tabindex]")]
        .filter(control => control.tabIndex >= 0 && !control.matches(":disabled") && control.getClientRects().length > 0);
    const first = controls[0];
    const last = controls.at(-1);
    const active = document.activeElement;
    if (!first || (nested.contains(active) && active !== (event.shiftKey ? first : last))) return;
    event.preventDefault();
    (event.shiftKey ? last : first).focus();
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

document.addEventListener("click", async ({ target }) => {
    const button = target instanceof Element ? target.closest("[data-copy-install]") : null;
    if (!button) return;
    const command = document.getElementById("install-command");
    const feedback = button.closest(".install-command")?.querySelector("[data-copy-feedback]");
    if (!command || !feedback) return;
    try {
        await navigator.clipboard.writeText(command.textContent);
        feedback.textContent = feedback.dataset.success;
    } catch {
        feedback.textContent = feedback.dataset.manual;
    }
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
Blazor.start({ webAssembly: { applicationCulture: document.documentElement.lang } })
    .then(() => Blazor.addEventListener("enhancedload", openWorkspaceDialog));
