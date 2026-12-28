export function attach(surface, dotnet) {
    const controller = new AbortController();
    const signal = controller.signal;
    let drag = null;
    const restore = d => {
        d.el.style.left = d.originalLeft;
        d.el.style.top = d.originalTop;
        d.el.style.zIndex = d.originalZ;
    };
    const finish = async (event, cancelled) => {
        if (!drag || event.pointerId !== drag.pointerId) return;
        const d = drag;
        drag = null;
        try { d.el.releasePointerCapture(event.pointerId); } catch { }
        restore(d);
        if (!cancelled && d.moved && surface.dataset.band === d.band) {
            try { await dotnet.invokeMethodAsync("DragFinished", d.band, d.name, d.x, d.y); } catch { }
        }
    };
    surface.addEventListener("pointerdown", event => {
        const el = event.target.closest("button[data-name]");
        if (!el || el.disabled || surface.dataset.disabled === "true" || event.button !== 0 || drag) return;
        const width = Number(surface.dataset.width), height = Number(surface.dataset.height);
        if (!(width > 0 && height > 0 && surface.clientWidth > 0 && surface.clientHeight > 0)) return;
        const x = Number(el.dataset.x), y = Number(el.dataset.y);
        drag = {
            el, pointerId: event.pointerId, band: surface.dataset.band, name: el.dataset.name,
            x, y, startX: x, startY: y, clientX: event.clientX, clientY: event.clientY,
            width, height, controlWidth: Number(el.dataset.w), controlHeight: Number(el.dataset.h),
            originalLeft: el.style.left, originalTop: el.style.top, originalZ: el.style.zIndex,
            sx: width / surface.clientWidth, sy: height / surface.clientHeight, moved: false
        };
        el.setPointerCapture(event.pointerId);
    }, { signal });
    surface.addEventListener("pointermove", event => {
        if (!drag || drag.pointerId !== event.pointerId) return;
        const d = drag;
        if (!d.moved && Math.hypot(event.clientX - d.clientX, event.clientY - d.clientY) < 4) return;
        d.moved = true;
        d.x = Math.min(Math.max(0, d.startX + (event.clientX - d.clientX) * d.sx), Math.max(0, d.width - d.controlWidth));
        d.y = Math.min(Math.max(0, d.startY + (event.clientY - d.clientY) * d.sy), Math.max(0, d.height - d.controlHeight));
        d.el.style.left = (100 * d.x / d.width) + "%";
        d.el.style.top = (100 * d.y / d.height) + "%";
        d.el.style.zIndex = "5";
    }, { signal });
    surface.addEventListener("pointerup", event => finish(event, false), { signal });
    surface.addEventListener("pointercancel", event => finish(event, true), { signal });
    return { dispose() { if (drag) restore(drag); drag = null; controller.abort(); } };
}
