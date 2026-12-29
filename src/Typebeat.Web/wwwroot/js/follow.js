/*
 * follow.js: progressive enhancement for the profile header's Follow button and mapper bell.
 *
 * Same shape as favourite.js (and deliberately so): without JS each control is a normal POST
 * that redirects back to the profile; with JS we intercept the submit, POST via fetch, and
 * repaint the button plus the follower/following counters in place, so the page never reloads.
 * Vanilla JS on purpose (no framework anywhere on this site).
 */
(function () {
    'use strict';

    document.addEventListener('submit', async function (e) {
        const form = e.target.closest && e.target.closest('.js-follow-form');
        if (!form) return;
        e.preventDefault();

        const btn = form.querySelector('[data-follow-btn]');
        if (btn && btn.dataset.busy) return;
        if (btn) btn.dataset.busy = '1';

        const body = new FormData(form); // carries the antiforgery token + returnUrl
        if (btn) body.append(btn.name, btn.value); // the state the button offers

        const send = function () {
            return fetch(form.action, {
                method: 'POST',
                credentials: 'same-origin',
                headers: { 'X-Requested-With': 'fetch' },
                body: body
            });
        };

        try {
            // Without an answer the request may still have arrived. It names the state it wants, so sending it again is safe.
            // After that the button stays as it was: a normal submit would leave the page, and its place in the list, for an error page.
            let res;
            try {
                res = await send().catch(send);
            } catch (err) {
                console.error(err);
                return;
            }

            // Not signed in (server redirects to /login); honour it.
            if (res.redirected) { window.location.href = res.url; return; }

            // The server answered, so the action may have committed: reload to show the real state.
            try {
                if (!res.ok) throw new Error('follow failed: ' + res.status);

                applyState(form, await res.json());
            } catch (err) {
                console.error(err);
                window.location.reload();
            }
        } finally {
            if (btn) delete btn.dataset.busy;
        }
    });

    function applyState(form, data) {
        const btn = form.querySelector('[data-follow-btn]');
        if (btn) {
            btn.classList.toggle('is-on', !!data.on);
            btn.value = String(!data.on);

            if (btn.dataset.followKind === 'mapper') {
                const label = data.on ? 'Unwatch' : 'Watch';
                btn.setAttribute('aria-label', label);
                btn.setAttribute('title', label);
            } else {
                // The follow button also swaps its fill: filled = "follow me", outlined = already following.
                btn.classList.toggle('btn-primary', !data.on);
                btn.classList.toggle('btn-ghost', !!data.on);
                btn.textContent = data.on ? 'following' : 'follow';
            }
        }

        const followers = document.querySelector('[data-follower-count]');
        setCount(followers, data.followers);
        if (followers) followers.nextElementSibling.textContent = data.followers === 1 ? 'follower' : 'followers';
        setCount(document.querySelector('[data-following-count]'), data.following);
    }

    function setCount(el, value) {
        if (el && typeof value === 'number') el.textContent = value.toLocaleString('en-US');
    }
})();
