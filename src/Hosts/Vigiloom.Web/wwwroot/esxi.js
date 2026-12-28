document.addEventListener("click", async event => {
    const button = event.target.closest("[data-esxi-test]");
    if (!button || button.disabled) return;
    const form = button.form;
    const result = button.nextElementSibling;
    const data = new FormData();
    for (const [key, field] of [["address", "Input.Target"], ["username", "Input.Username"], ["password", "Input.Password"], ["__RequestVerificationToken", "__RequestVerificationToken"]]) {
        const value = form.elements.namedItem(field)?.value;
        if (!value) {
            result.className = "warn";
            result.textContent = button.dataset.required;
            return;
        }
        data.set(key, value);
    }
    button.disabled = true;
    result.className = "";
    result.textContent = button.dataset.pending;
    try {
        const response = await fetch("/devices/esxi/test", { method: "POST", body: data, redirect: "error" });
        if (!response.ok) throw new Error();
        const { connected, message } = await response.json();
        if (result.textContent) {
            result.className = connected ? "good" : "bad";
            result.textContent = message;
        }
    } catch {
        if (result.textContent) {
            result.className = "bad";
            result.textContent = button.dataset.error;
        }
    } finally {
        button.disabled = false;
    }
});

document.addEventListener("input", event => {
    const form = event.target.closest(".device-editor");
    if (form?.querySelector(".esxi-login")) form.querySelector(".esxi-login output").textContent = "";
});
