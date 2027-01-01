// Optional Jellyfin Web 12.4 integration. Only observe the current user's own album.
(() => {
    'use strict';
    let active;
    let painting = false;

    function stop() {
        const old = active;
        active = undefined;
        if (!old) return;
        clearTimeout(old.timer);
        clearInterval(old.fallback);
        window.Events?.off(old.api, 'message', old.message);
    }

    function schedule(state) {
        clearTimeout(state.timer);
        state.timer = setTimeout(() => check(state), 800);
    }

    async function check(state) {
        if (state !== active || state.busy || document.hidden) return;
        const { page, id, api, user } = state;
        if (!page.isConnected || api !== window.ApiClient || api.getCurrentUserId() !== user) return stop();
        state.busy = true;
        try {
            const item = await api.getItem(user, id);
            if (active !== state) return;
            if (item?.Type !== 'MusicAlbum' || item.Id !== id) return stop();
            const revision = JSON.stringify([item.Name, item.ProductionYear, item.RunTimeTicks, item.ChildCount]);
            if (state.revision === undefined) state.revision = revision;
            if (revision === state.revision || document.hidden || !page.getClientRects().length ||
                document.querySelector('dialog[open], [role="dialog"]:not([hidden]), .actionSheet') ||
                document.activeElement?.matches('input, textarea, select, [contenteditable="true"]')) return;

            // Reuse the stock detail controller and its own playback and menu bindings.
            // Pair its unsubscribe and subscribe hooks, without navigating or reloading the document.
            painting = true;
            try {
                page.dispatchEvent(new CustomEvent('viewbeforehide', { detail: {} }));
                page.dispatchEvent(new CustomEvent('viewshow', { detail: { isRestored: false } }));
                state.revision = revision;
            } finally { painting = false; }
        } catch {
            // A transient disconnect must not interrupt playback or navigation.
        } finally { state.busy = false; }
    }

    document.addEventListener('viewbeforehide', event => {
        if (!painting && event.target === active?.page) stop();
    }, true);
    document.addEventListener('viewshow', event => {
        if (painting) return;
        stop();
        const api = window.ApiClient;
        if (event.target.id !== 'itemDetailPage' || !api?.getCurrentUserId) return;
        const params = new URLSearchParams(location.hash.split('?')[1]);
        const id = params.get('id')?.toLowerCase();
        if (!id || !/^[a-f0-9]{32}$/.test(id) ||
            (params.has('serverId') && params.get('serverId') !== api.serverId())) return;
        const user = api.getCurrentUserId();
        if (!user) return;
        const state = active = { page: event.target, api, user, id };
        state.message = (_, message) => {
            if (message?.MessageType === 'LibraryChanged') schedule(state);
        };
        window.Events?.on(api, 'message', state.message);
        // Delivery of library notifications depends on the client session.
        state.fallback = setInterval(() => check(state), 15000);
        check(state);
    }, true);
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden && active) check(active);
    });
})();
