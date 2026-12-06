const connectionNotice = document.getElementById("components-reconnect-modal");
const retry = connectionNotice.querySelector("[data-reconnect]");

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

Blazor.start({ webAssembly: { applicationCulture: document.documentElement.lang } });
