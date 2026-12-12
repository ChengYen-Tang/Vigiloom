export function watch(owner, kind, id) {
    const source = new EventSource(`/api/v1/public/${kind}/${id}/events`);
    const revalidate = () => owner.invokeMethodAsync("RevalidateAsync").catch(() => {});
    source.addEventListener("unavailable", () => {
        source.close();
        revalidate();
    });
    source.addEventListener("error", revalidate);
    return DotNet.createJSObjectReference({ stop: () => source.close() });
}
