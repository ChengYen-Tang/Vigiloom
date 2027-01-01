// Re-read the current authorized view. Never apply remote values to an edited form.
await workspaceStarted;
let stream, timer, busy, edited, refreshUrl, refreshRequest;
let lastRead = Date.now();
let pending = false;
let urgent = false;
const workspace = () => document.querySelector(".console[data-areas]");
const monitoring = /\b(Ping|Speed|Host|HostLogs|Application|Events)\b/;

// Keep only disclosure state for this view. Live data can reorder or temporarily omit rows.
const disclosures = new Map();
document.addEventListener("toggle", ({ target }) => {
    // Enhanced navigation can emit a close event while reconciling the server markup.
    if (!busy && target.matches("details[data-live-detail]"))
        disclosures.set(target.dataset.liveDetail, target.open);
}, true);

function schedule(priority) {
    if (!workspace()) return;
    pending = true;
    urgent ||= priority;
    if (document.hidden || busy || (timer && !priority)) return;
    clearTimeout(timer);
    timer = setTimeout(refresh, urgent ? 120 : Math.max(250, lastRead + 10000 - Date.now()));
}

function refresh() {
    timer = null;
    if (!pending || busy || document.hidden || !workspace()) return;
    if (document.querySelector(".agent-fleet, [data-download][aria-busy=true]")) return;
    if (edited?.isConnected) {
        if (urgent) {
            const root = document.querySelector("dialog[data-workspace-dialog][open]") ?? workspace();
            const notice = root.querySelector(".live-notice");
            if (notice) notice.hidden = false;
        }
        return;
    }
    if (document.activeElement.matches("form input, textarea, select, [contenteditable]") ||
        document.querySelector("details.navigation-select[open], .tree-switch:checked, dialog[open]:not([data-workspace-dialog])") ||
        !window.getSelection().isCollapsed) {
        timer = setTimeout(refresh, 1500);
        return;
    }
    pending = urgent = false;
    for (const panel of document.querySelectorAll("details[data-live-detail]"))
        disclosures.set(panel.dataset.liveDetail, panel.open);
    refreshUrl = location.href;
    document.documentElement.setAttribute("data-live-refresh", "");
    // Prevent edits between the clean check and the enhanced DOM update.
    for (const form of document.querySelectorAll("form[method=post]:not([inert])")) {
        form.dataset.refreshLock = "";
        form.inert = true;
    }
    // Enhanced navigation can set the destination itself as Referer even on a user click.
    const url = new URL(refreshUrl);
    url.search += (url.search ? "&" : "?") + "_live=1";
    refreshRequest = url.href;
    Blazor.navigateTo(refreshRequest, { replaceHistoryEntry: true });
}

function disconnect() {
    stream?.close();
    stream = null;
    clearTimeout(timer);
    timer = null;
}

function connect() {
    if ((document.hidden && !edited?.isConnected) || workspace()?.dataset.live !== "session") return disconnect();
    if (stream) return;
    stream = new EventSource("/api/v1/workspace/changes");
    let reconnecting = false;
    stream.onerror = () => { reconnecting = true; };
    stream.onmessage = event => {
        if (event.data === "ready") {
            if (reconnecting) schedule(!monitoring.test(workspace()?.dataset.areas));
            reconnecting = false;
            return;
        }
        const areas = workspace()?.dataset.areas.split(", ") ?? [];
        const relevant = event.data.split(", ").filter(area => areas.includes(area));
        if (relevant.length) schedule(relevant.some(area => !monitoring.test(area)));
    };
}

function track(event) {
    if (event.target.form && event.target.matches("input, textarea, select")) edited = event.target;
}
document.addEventListener("input", track, true);
document.addEventListener("change", track, true);
document.addEventListener("reset", () => {
    edited = null;
    if (pending) schedule(urgent);
});
Blazor.addEventListener("enhancednavigationstart", () => {
    busy = true;
    clearTimeout(timer);
    timer = null;
    pending = urgent = false;
});
Blazor.addEventListener("enhancednavigationend", () => {
    busy = false;
    document.documentElement.removeAttribute("data-live-refresh");
    for (const form of document.querySelectorAll("[data-refresh-lock]")) {
        form.inert = false;
        delete form.dataset.refreshLock;
    }
    if (location.href === refreshRequest) {
        history.replaceState(history.state, "", refreshUrl);
        for (const panel of document.querySelectorAll("details[data-live-detail]")) {
            const open = disclosures.get(panel.dataset.liveDetail);
            if (open !== undefined) panel.open = open;
            else if (panel.dataset.liveDetail.startsWith("runtime-")) panel.open = false;
        }
    } else {
        disclosures.clear();
    }
    if (location.href !== refreshUrl) edited = null;
    refreshUrl = refreshRequest = null;
    lastRead = Date.now();
    connect();
    if (pending) schedule(urgent);
});
window.addEventListener("pagehide", disconnect);
window.addEventListener("pageshow", connect);
document.addEventListener("visibilitychange", () => {
    connect();
    if (!document.hidden && (pending || !edited?.isConnected)) schedule(urgent);
});
// Recover missed messages and time-based state changes. Anonymous clients never subscribe.
setInterval(() => {
    const view = workspace();
    if (!view || document.hidden) return;
    if (stream?.readyState === EventSource.CLOSED) {
        disconnect();
        connect();
    }
    const maxAge = monitoring.test(view.dataset.areas) ? 55000 : 295000;
    if (!edited && Date.now() - lastRead >= maxAge) schedule(false);
}, 60000);
connect();
