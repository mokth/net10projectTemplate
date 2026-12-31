export async function download(formId) {
    const form = document.getElementById(formId);
    if (!form) return 0;

    const body = new URLSearchParams(new FormData(form));
    const response = await fetch(form.action, {
        method: "POST",
        body,
        credentials: "same-origin",
        redirect: "manual"
    });
    if (!response.ok) {
        return response.type === "opaqueredirect" ? 403 : response.status;
    }

    const disposition = response.headers.get("content-disposition") ?? "";
    const name = /\bSupplier-performance-\d{8}\.(?:xlsx|pdf)\b/.exec(disposition)?.[0];
    if (!name) return 0;

    const blob = await response.blob();
    if (!form.isConnected || form.elements.namedItem("payload")?.value !== body.get("payload")) return 0;
    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = url;
    link.download = name;
    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 30_000);
    return response.status;
}
