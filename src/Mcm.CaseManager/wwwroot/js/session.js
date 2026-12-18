// Keeps the sign-in alive while the person is working, and ends it after inactivity (SEC-5).
//
// Work in a Blazor page travels over one open connection, so the sign-in cookie never saw a
// request to renew it: 30 minutes after a page load the cookie ran out however busy the person
// was, and the next reload (after a lost connection, say) went back to the sign-in page. Here,
// while there is keyboard, mouse or touch activity, the page tells the server every couple of
// minutes, and the server renews the cookie. Activity is shared between tabs through
// localStorage. After the idle limit with no activity in any tab, the page signs out on the
// server (logged as a timeout) and goes to the sign-in page.
(() => {
    const script = document.currentScript;
    const idleMs = Number(script?.dataset.idleMinutes || 30) * 60 * 1000;
    const pingEveryMs = 2 * 60 * 1000;
    const key = 'mcm.lastActivity';

    const userId = script?.dataset.userId || '';

    let lastActivity = Date.now();
    // The page load renews the cookie only once half its life has passed, so the first
    // activity always pings.
    let lastPing = 0;
    let stopped = false;
    // Without shared storage, one tab can't see activity in another, so an idle tab mustn't
    // sign the whole browser out: it only stops renewing, and the cookie runs out on its own.
    let storageOk = true;

    const sharedLastActivity = () => {
        let stored = NaN;
        try { stored = Number(localStorage.getItem(key)); } catch { storageOk = false; }
        return Number.isFinite(stored) && stored > lastActivity ? stored : lastActivity;
    };

    let lastShared = 0;
    const noteActivity = () => {
        const now = Date.now();
        lastActivity = now;
        // Sharing every key press with other tabs is needless; once every few seconds is enough.
        if (now - lastShared > 5000) {
            lastShared = now;
            try { localStorage.setItem(key, String(now)); } catch { storageOk = false; }
        }
    };

    // Moving the mouse or scrolling while reading counts too.
    for (const type of ['keydown', 'pointerdown', 'pointermove', 'wheel', 'scroll', 'touchstart']) {
        window.addEventListener(type, noteActivity, { capture: true, passive: true });
    }

    // Signs out on the server, so the cookie can't be renewed afterwards, then shows sign-in.
    const endSession = () => {
        stopped = true;
        const form = document.getElementById('session-timed-out');
        if (!storageOk) return; // see storageOk: the cookie runs out by itself
        if (form) form.submit(); else window.location.assign('sign-in?timedOut=1');
    };

    const tick = async () => {
        if (stopped) return;
        const now = Date.now();
        const active = sharedLastActivity();
        if (now - active >= idleMs) {
            endSession();
            return;
        }
        if (active > lastPing && now - lastPing >= pingEveryMs) {
            lastPing = now;
            try {
                const response = await fetch('session/alive?user=' + encodeURIComponent(userId), {
                    method: 'POST', credentials: 'same-origin', redirect: 'manual', cache: 'no-store'
                });
                // Not signed in any more (signed out in another tab, or the account was
                // disabled), or signed in as someone else in another tab (409): reload, so the
                // server shows what this browser is now signed in as, and this tab's open
                // session ends with it.
                if (response.type === 'opaqueredirect' || response.status === 401 || response.status === 409) {
                    stopped = true;
                    window.location.reload();
                }
            } catch {
                // Offline or the server is restarting: try again on the next tick.
                lastPing = 0;
            }
        }
    };

    setInterval(tick, 30 * 1000);
})();
