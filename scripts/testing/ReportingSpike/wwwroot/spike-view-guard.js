// Synthetic prototype only. Never use the browser guard as an authorization
// boundary: it only removes stale UI when an interactive circuit cannot update.
(() => {
    const content = document.querySelector('[data-spike-view-stamp]');
    if (!content) return;
    const stamp = content.dataset.spikeViewStamp;
    const sessionUrl = new URL('spike/session', document.baseURI);
    const unavailableUrl = new URL('spike/unavailable', document.baseURI);
    let timer, controller, generation = 0, ended = false;

    const setState = state => document.documentElement.dataset.spikeViewState = state;
    const cancel = () => {
        generation++;
        clearTimeout(timer);
        controller?.abort();
        controller = undefined;
    };
    const deny = () => {
        cancel();
        ended = true;
        setState('denied');
        // Navigate away from stale markup/reconnection UI, even when the
        // server-side circuit has already been rejected. No document in target.
        location.replace(unavailableUrl.href);
    };
    async function check() {
        if (ended || document.hidden) return;
        cancel();
        const current = generation;
        const request = new AbortController();
        controller = request;
        const timeout = setTimeout(() => request.abort(), 3000);
        try {
            const response = await fetch(sessionUrl, {
                credentials: 'same-origin', cache: 'no-store', redirect: 'error', signal: request.signal
            });
            if (current !== generation || ended) return;
            if (!response.ok) { deny(); return; }
            const data = await response.json();
            if (current !== generation || ended || document.hidden) return;
            if (!data.authorized || data.viewStamp !== stamp) { deny(); return; }
            setState('allowed');
            timer = setTimeout(check, 2000);
        } catch {
            if (current === generation && !ended) deny();
        } finally {
            clearTimeout(timeout);
            if (controller === request) controller = undefined;
        }
    }
    function suspend() { cancel(); if (!ended) setState('checking'); }
    document.addEventListener('visibilitychange', () => {
        suspend();
        if (!document.hidden) void check();
    });
    window.addEventListener('pagehide', suspend);
    window.addEventListener('pageshow', event => { if (event.persisted) { suspend(); void check(); } });
    window.addEventListener('offline', deny);
    setState('checking');
    void check();
})();
