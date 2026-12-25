/*
 * favourite.js: progressive enhancement for the beatmapset card favourite buttons.
 *
 * Without JS the favourite form is a normal POST that redirects (and reloads the page,
 * jumping to the top). With JS we intercept the submit, POST via fetch, and update the
 * heart + count in place; the grid never reloads and scroll position is preserved.
 * Vanilla JS on purpose (no framework anywhere on this site).
 */
(function () {
    'use strict';

    document.addEventListener('submit', async function (e) {
        const form = e.target.closest && e.target.closest('.js-fav-form');
        if (!form) return;
        e.preventDefault();

        const btn = form.querySelector('[data-fav-btn]');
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
            // After that the heart stays as it was: a normal submit would leave the page, and its place in the list, for an error page.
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
                if (!res.ok) throw new Error('favourite failed: ' + res.status);

                applyState(form, await res.json());
            } catch (err) {
                console.error(err);
                window.location.reload();
            }
        } finally {
            if (btn) delete btn.dataset.busy;
        }
    });

    // Every card of the set: a profile can show one map under Maps and under Favourites. A map's own page has a drawn heart instead.
    function applyState(form, data) {
        const card = form.closest('.bset-card');
        if (!card) { paintPage(form.querySelector('[data-fav-btn]'), data); return; }

        const id = card.dataset.setId;
        document.querySelectorAll('.bset-card[data-set-id="' + id + '"]').forEach(function (card) { paint(card, data); });
    }

    function paintPage(btn, data) {
        btn.classList.toggle('is-on', !!data.favourited);
        btn.value = String(!data.favourited);
        btn.title = data.favourited ? 'Favourited' : 'Favourite';
        btn.setAttribute('aria-label', data.favourited ? 'Favourited, click to remove' : 'Favourite');
        btn.setAttribute('aria-pressed', String(!!data.favourited));

        const countEl = document.querySelector('.set-header [data-fav-count]');
        if (countEl && typeof data.count === 'number') countEl.textContent = data.count.toLocaleString('en-US');
    }

    function paint(card, data) {
        const btn = card.querySelector('[data-fav-btn]');
        if (btn) {
            btn.classList.toggle('is-on', !!data.favourited);
            btn.value = String(!data.favourited);
            btn.textContent = data.favourited ? '♥' : '♡'; // ♥ / ♡
            btn.setAttribute('aria-label', data.favourited ? 'Remove from favourites' : 'Add to favourites');
        }
        const countEl = card.querySelector('[data-fav-count]');
        if (countEl && typeof data.count === 'number') {
            countEl.textContent = data.count.toLocaleString('en-US');
        }
    }
})();
