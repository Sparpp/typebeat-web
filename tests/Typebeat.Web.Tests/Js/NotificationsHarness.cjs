// Drives the served wwwroot/js/notifications.js over a stand-in header bell. The harness answers the requests itself, one by one, and prints
// what was asked for, what the panel shows and whether the page was left.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const script = fs.readFileSync(path.join(path.dirname(process.argv[2]), 'notifications.js'), 'utf8');
const settle = () => new Promise(setImmediate);

function page(bodyClass) {
    const listeners = {}, requests = [], left = [], classes = new Set();
    let submit;

    class Element {
        constructor(more) { this.dataset = {}; Object.assign(this, more); }
        setAttribute() {}
        querySelector() { return null; }
        closest() { return null; }
    }

    const panel = new Element({ hidden: true, innerHTML: 'nothing yet' });
    const root = new Element({
        classList: { add: name => classes.add(name), remove: name => classes.delete(name), contains: name => classes.has(name) },
        querySelector: selector => (selector === '[data-notif-panel]' ? panel : null),
        contains: () => false,
    });
    const toggle = new Element({ closest: selector => (selector === '[data-notif]' ? root : toggle) });

    // The rows and the "mark all read" form are the panel's text here: 'unread: a' or 'read: a'.
    const row = { classList: { remove() { panel.innerHTML = panel.innerHTML.replace('unread', 'read'); } }, querySelector: () => null };
    const form = new Element({ action: '/readall', closest: () => form, remove() {}, submit() { left.push('submit'); } });

    vm.runInNewContext(script, {
        Element, console: { error() {} }, FormData: class {},
        document: {
            body: { classList: { contains: name => name === bodyClass } },
            addEventListener(type, listener) { if (type === 'submit') submit = listener; else listeners[type] = listener; },
            querySelector: selector => (selector === '[data-notif].is-open' && classes.has('is-open') ? root : null),
            querySelectorAll: selector => (selector === '.notif-row.is-unread' && panel.innerHTML.startsWith('unread') ? [row] : []),
        },
        window: { location: { set href(url) { left.push(url); } } },
        fetch: url => new Promise((resolve, reject) => { requests.push({ url, resolve, reject }); }),
    });

    return {
        click: () => listeners.click({ target: toggle, button: 0, preventDefault() {} }),
        markAllRead: () => submit({ target: form, preventDefault() {} }),
        async answer(index, text) {
            requests[index].resolve({ ok: text !== null, status: 503, text: () => Promise.resolve(text) });
            await settle();
        },
        async drop(index) { requests[index].reject(new TypeError('Failed to fetch')); await settle(); },
        result: () => ({ requests: requests.map(r => r.url).join(' '), shows: panel.innerHTML, open: classes.has('is-open'), left: left.join(' ') }),
    };
}

const scenarios = {
    async openedAgain(p) {
        p.click(); await p.answer(0, 'read: a');
        p.click(); p.click(); await p.answer(1, 'unread: a b');
    },
    // Closed before the answer: it is not shown, nor missed, whatever it is.
    async closedBeforeTheAnswer(p) {
        p.click(); p.click(); await p.drop(0);
        p.click(); p.click(); await p.answer(1, null);
    },
    async refreshFails(p) {
        p.click(); await p.answer(0, 'read: a');
        p.click(); p.click(); await p.drop(1);
    },
    // Marked read while a list from before that is still on its way.
    async markedReadMeanwhile(p) {
        p.click(); await p.answer(0, 'unread: a');
        p.click(); p.click(); p.markAllRead();
        await p.answer(2, '{}');
        await p.answer(1, 'unread: a');
        await p.answer(3, 'read: a');
    },
    async markedRead(p) {
        p.click(); await p.answer(0, 'unread: a');
        p.markAllRead(); await p.answer(1, '{}');
    },
    async firstLoadFails(p) { p.click(); await p.answer(0, null); },
    async markAllReadFails(p) {
        p.click(); await p.answer(0, 'unread: a');
        p.markAllRead(); await p.drop(1);
    },
};

(async () => {
    const results = {};
    for (const [name, run] of Object.entries(scenarios)) {
        for (const where of ['site', 'game']) {
            const p = page(where + '-page');
            await run(p).catch(err => { results.error = name + ': ' + err; });
            results[name + '-' + where] = p.result();
        }
    }
    process.stdout.write(JSON.stringify(results));
})();
