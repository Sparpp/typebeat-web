/*
 * kept-text.js: a text the site did not take is put back in its box.
 *
 * A comment sent after the sign-in ran out was answered with the sign-in page, and what had been written was gone: a signed-in page
 * is not stored, so the browser's back button brings an empty box. A sent text is noted here for this tab. If the answer is the
 * sign-in page, the note stays until its writer has the box in front of them again. If it is the form's own page, the site has the
 * text, and the note goes, unless the page marks the box with data-refused.
 */
(function () {
    'use strict';

    const KEY = 'typebeat.sent-text';

    function read() {
        try { return JSON.parse(sessionStorage.getItem(KEY)); } catch (e) { return null; }
    }

    function write(note) {
        try {
            if (note) sessionStorage.setItem(KEY, JSON.stringify(note));
            else sessionStorage.removeItem(KEY);
        } catch (e) { console.error(e); }
    }

    // The account menu's first entry: the profile of whoever is signed in.
    function writer() {
        const profile = document.querySelector('.user-menu__item');
        return profile ? profile.getAttribute('href') : null;
    }

    function putBack(note, box) {
        write(note);
        box.value = note.text;

        const folded = box.closest('details');
        if (folded) folded.open = true;

        // Still there after a reload, as it now stands.
        box.addEventListener('input', function () {
            note.text = box.value;
            write(note.text ? note : null);
        });
    }

    const note = read();

    if (note && location.pathname === '/login') {
        note.refused = true;
        write(note);
    } else if (note && new URL(note.form).pathname === location.pathname) {
        const box = Array.from(document.querySelectorAll('textarea')).find(function (b) { return b.form && b.form.action === note.form; });

        if (box && box.hasAttribute('data-refused')) note.refused = true;

        if (!note.refused || (writer() && writer() !== note.by)) write(null);
        else if (box) putBack(note, box);
    }

    window.addEventListener('submit', function (e) {
        if (e.defaultPrevented) return;

        const box = e.target.querySelector('textarea');

        if (box) {
            write({ form: e.target.action, text: box.value, by: writer(), refused: false });
            return;
        }

        // Another form of the page is sent: a text still being written is put back on the page that follows.
        const unsent = Array.from(document.querySelectorAll('textarea')).find(function (b) { return b.form && b.value !== b.defaultValue; });
        if (unsent) write({ form: unsent.form.action, text: unsent.value, by: writer(), refused: true });
    });
})();
