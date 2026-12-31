(() => {
    const script = document.currentScript;
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    if (!zone) return;
    const cookie = script.dataset.cookie + "=" + encodeURIComponent(zone);
    const matches = () => document.cookie.split(/;\s*/).includes(cookie);
    if (matches()) return;
    document.cookie = cookie + "; Path=/; SameSite=Lax; Max-Age=31536000" + (location.protocol === "https:" ? "; Secure" : "");
    // Render server-side tables and calendar filters in the same zone as the charts.
    if (matches() && script.dataset.zone !== zone && script.dataset.method === "GET") location.reload();
})();
