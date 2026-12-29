// Drives the served wwwroot/js/notifications.js over a stand-in bell that shows a number, and prints what the bell shows and is
// called once its list has been fetched, with and without a "mark all read" in it, and once that is pressed.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const script = fs.readFileSync(path.join(path.dirname(process.argv[2]), 'notifications.js'), 'utf8');
const settle = async () => { for (let i = 0; i < 20; i++) await new Promise(setImmediate); };

async function open(unreadInList, markAllRead) {
    const listeners = {}, lit = new Set(['is-on']), opened = new Set();
    let number = '3', name = 'Notifications, 3 unread';

    class Element {
        constructor(more) { this.dataset = {}; Object.assign(this, more); }
        setAttribute() {}
        querySelector() { return null; }
        closest() { return null; }
    }

    const form = new Element({ action: '/readall', closest: () => form, remove() {} });
    const panel = new Element({ innerHTML: '', querySelector: s => (s === '.js-notif-readall' && panel.innerHTML === 'unread' ? form : null) });
    const bell = new Element({
        classList: { remove: c => lit.delete(c) }, closest: s => (s === '[data-notif]' ? root : bell),
        setAttribute(attribute, value) { if (attribute === 'aria-label') name = value; },
    });
    const root = new Element({
        classList: { add: c => opened.add(c), remove: c => opened.delete(c), contains: c => opened.has(c) },
        querySelector: s => (s === '[data-notif-panel]' ? panel : bell), contains: () => true,
    });
    const found = { '[data-notif-badge]': () => number && { remove() { number = null; } }, '.notif-bell__btn': () => bell };

    vm.runInNewContext(script, {
        Element, console: { error() {} }, FormData: class {}, window: { location: {} },
        document: {
            body: { classList: { contains: () => false } },
            addEventListener: (type, listener) => { listeners[type] = listener; },
            querySelector: s => (found[s] ? found[s]() : null),
            querySelectorAll: () => [],
        },
        fetch: async () => ({ ok: true, text: async () => (unreadInList ? 'unread' : 'nothing new') }),
    });

    listeners.click({ target: bell, button: 0, preventDefault() {} });
    await settle();
    if (markAllRead) { listeners.submit({ target: form, preventDefault() {} }); await settle(); }
    return [number, lit.has('is-on'), name];
}

(async () => {
    process.stdout.write(JSON.stringify({
        readInAnotherTab: await open(false),
        stillUnread: await open(true),
        markedRead: await open(true, true),
    }));
})();
