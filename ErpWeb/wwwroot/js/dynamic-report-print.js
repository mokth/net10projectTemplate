export async function submitDynamicReportRender(antiforgeryUrl, renderUrl, mode, rowVersion, filtersJson, layoutVersionId) {
    const normalizedMode = (mode || "print").toLowerCase();
    let previewWin = null;

    try {
        if (normalizedMode === "print") {
            previewWin = window.open("", "_blank");
            if (previewWin) {
                try {
                    previewWin.document.open();
                    previewWin.document.write(
                        "<!doctype html><html lang='en'><head><meta charset='utf-8'><title>Preparing Report…</title></head>" +
                        "<body style='font:15px system-ui,-apple-system,Segoe UI,sans-serif;padding:24px;color:#334155'>Generating report preview…</body></html>");
                    previewWin.document.close();
                } catch {
                    // Ignore transient about:blank placeholder errors.
                }
            }
        }

        const tokenResp = await fetch(antiforgeryUrl, {
            method: "GET",
            credentials: "include",
            cache: "no-store"
        });

        if (!tokenResp.ok) {
            closePreviewWindow(previewWin);
            return {
                ok: false,
                message: tokenResp.status === 401 || tokenResp.status === 403
                    ? "Your session or permission is no longer valid. Refresh the page and sign in again."
                    : "Unable to acquire a fresh security token for printing."
            };
        }

        const tokenData = await tokenResp.json();
        const fieldName = tokenData?.fieldName || "__RequestVerificationToken";
        const requestToken = tokenData?.requestToken;
        if (!requestToken) {
            closePreviewWindow(previewWin);
            return { ok: false, message: "Security token response was empty." };
        }

        const body = new URLSearchParams();
        body.set(fieldName, requestToken);
        body.set("mode", normalizedMode);
        body.set("rowVersion", rowVersion || "");
        body.set("filtersJson", filtersJson || "[]");
        if (layoutVersionId) body.set("layoutVersionId", layoutVersionId);

        const renderResp = await fetch(renderUrl, {
            method: "POST",
            credentials: "include",
            cache: "no-store",
            headers: {
                "Content-Type": "application/x-www-form-urlencoded; charset=UTF-8"
            },
            body: body.toString()
        });

        if (!renderResp.ok) {
            closePreviewWindow(previewWin);
            const detail = await readErrorMessage(renderResp);
            return { ok: false, message: detail };
        }

        if (normalizedMode === "pdf" || normalizedMode === "xlsx" || normalizedMode === "csv") {
            const blob = await renderResp.blob();
            const fallbackExt = normalizedMode === "xlsx" ? "xlsx" : normalizedMode === "csv" ? "csv" : "pdf";
            const fileName = extractFileName(renderResp.headers.get("content-disposition")) || `dynamic-report.${fallbackExt}`;
            const blobUrl = URL.createObjectURL(blob);
            const anchor = document.createElement("a");
            anchor.href = blobUrl;
            anchor.download = fileName;
            anchor.style.display = "none";
            document.body.appendChild(anchor);
            anchor.click();
            anchor.remove();
            setTimeout(() => URL.revokeObjectURL(blobUrl), 60000);
            return { ok: true, message: null };
        }

        const html = await renderResp.text();
        if (!previewWin || previewWin.closed) {
            return {
                ok: false,
                message: "Pop-up was blocked by the browser. Allow pop-ups for this site or use Download PDF."
            };
        }

        previewWin.document.open();
        previewWin.document.write(html);
        previewWin.document.close();
        try {
            previewWin.opener = null;
        } catch {
            // Some browsers make opener read-only.
        }

        return { ok: true, message: null };
    } catch (error) {
        closePreviewWindow(previewWin);
        return {
            ok: false,
            message: error instanceof Error ? error.message : "Unable to submit report request."
        };
    }
}

function closePreviewWindow(win) {
    if (!win) {
        return;
    }
    try {
        if (!win.closed) {
            win.close();
        }
    } catch {
        // Ignore close errors.
    }
}

function extractFileName(contentDisposition) {
    if (!contentDisposition) {
        return null;
    }

    const utf8Match = /filename\*\s*=\s*UTF-8''([^;]+)/i.exec(contentDisposition);
    if (utf8Match && utf8Match[1]) {
        try {
            return decodeURIComponent(utf8Match[1].trim().replace(/^["']|["']$/g, ""));
        } catch {
            return utf8Match[1].trim();
        }
    }

    const asciiMatch = /filename\s*=\s*"?([^";]+)"?/i.exec(contentDisposition);
    if (asciiMatch && asciiMatch[1]) {
        return asciiMatch[1].trim();
    }

    return null;
}

async function readErrorMessage(resp) {
    try {
        const contentType = (resp.headers.get("content-type") || "").toLowerCase();
        if (contentType.includes("json")) {
            const data = await resp.json();
            if (typeof data === "string" && data.trim()) {
                return data.trim();
            }
            const msg = data?.detail || data?.error || data?.title;
            if (typeof msg === "string" && msg.trim()) {
                return msg.trim();
            }
        } else {
            const text = (await resp.text()).trim();
            if (text && text.length <= 300 && !text.startsWith("<")) {
                return text.replace(/^"|"$/g, "");
            }
        }
    } catch {
        // Fall through to status message.
    }

    if (resp.status === 401 || resp.status === 403) {
        return "You do not have permission to print or export this report.";
    }
    if (resp.status === 409) {
        return "This report definition was updated. Reload the report and run it again.";
    }
    if (resp.status === 429) {
        return "Too many reports are currently running. Please retry in a moment.";
    }
    return `Unable to render report (HTTP ${resp.status}).`;
}
