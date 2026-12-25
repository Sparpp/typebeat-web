// The header account menu (backlog 505): a native <details>, so opening and closing already work
// without this file. All it adds is closing the menu on a click outside it or on Escape, the way
// the notification bell's panel closes.
(function () {
    'use strict';

    function openMenus() {
        return document.querySelectorAll('[data-user-menu][open]');
    }

    document.addEventListener('click', function (e) {
        openMenus().forEach(function (menu) {
            if (!menu.contains(e.target)) menu.removeAttribute('open');
        });
    });

    document.addEventListener('focusout', function (e) {
        openMenus().forEach(function (menu) {
            if (menu.contains(e.target) && e.relatedTarget && !menu.contains(e.relatedTarget)) menu.removeAttribute('open');
        });
    });

    document.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape') return;

        openMenus().forEach(function (menu) {
            menu.removeAttribute('open');
            if (!menu.contains(document.activeElement)) return;

            // The browser game gets no keys while the header has the focus.
            var summary = menu.querySelector('summary');
            if (document.body.classList.contains('game-page')) document.activeElement.blur();
            else if (summary) summary.focus();
        });
    });
})();
