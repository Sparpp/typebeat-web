/*
 * submit-once.js: a form that is already on its way is not sent again.
 *
 * A double click on Register made the account with its first click and answered the second, the only answer the player
 * got to see, with "Username is already taken".
 */
(function () {
    'use strict';

    const AGAIN_AFTER = 10000; // ms. An answer this slow may never come, so the form can be sent again.
    let sent = new WeakMap();

    // On the window, so after the scripts that send a form themselves (favourite.js and the like) have taken theirs.
    window.addEventListener('submit', function (e) {
        const form = e.target;
        if (e.defaultPrevented || form.method !== 'post') return;

        if (Date.now() - sent.get(form) < AGAIN_AFTER) e.preventDefault();
        else sent.set(form, Date.now());
    });

    // The browser may keep the page for its back button, and by then the form has been answered.
    window.addEventListener('pageshow', function (e) { if (e.persisted) sent = new WeakMap(); });
})();
