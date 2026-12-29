// Drives the served wwwroot/js/card-download.js over two cards whose sizes answer when the harness says so, always with "nothing to choose"
// (a map whose audio is its video), and prints what was downloaded and which panels are left open.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const script = fs.readFileSync(path.join(path.dirname(process.argv[2]), 'card-download.js'), 'utf8');

function page() {
    const listeners = {}, answers = {}, downloads = [];

    const card = id => {
        const node = { open: false };
        node.option = { href: '/beatmapsets/' + id + '/download', focus() {}, closest: () => null };
        node.panel = {
            dataset: { dlSizes: id },
            classList: { add() { node.open = true; }, remove() { node.open = false; } },
            querySelector: () => node.option,
        };
        node.toggle = { focus() {}, setAttribute() {}, closest: wanted => (wanted === '.bset-card' ? node : node.toggle) };
        node.querySelector = () => node.panel;
        return node;
    };

    vm.runInNewContext(script, {
        console: { error() {} },
        document: { addEventListener: (type, listener) => { listeners[type] = listener; } },
        window: { location: { set href(url) { downloads.push(url); } } },
        fetch: id => new Promise(resolve => {
            answers[id] = () => resolve({ ok: true, json: () => Promise.resolve({ full: 1, audioOnly: null, audioOnlyAvailable: false }) });
        }),
    });

    return {
        first: card('1'), second: card('2'), downloads,
        click(target) {
            listeners.click({ target, preventDefault() {} });
            // The browser follows a clicked link by itself.
            if (target.href) downloads.push(target.href);
        },
        escape: () => listeners.keydown({ key: 'Escape' }),
        answer: async id => { answers[id](); await new Promise(setImmediate); },
    };
}

// Opens the first card's panel, does something, and lets the sizes arrive.
async function run(between) {
    const p = page();
    p.click(p.first.toggle);
    between(p);
    await p.answer('1');
    return { downloads: p.downloads, open: [p.first.open, p.second.open] };
}

(async () => {
    process.stdout.write(JSON.stringify({
        waiting: await run(() => {}),
        chosen: await run(p => p.click(p.first.option)),
        escaped: await run(p => p.escape()),
        reopened: await run(p => { p.escape(); p.click(p.first.toggle); }),
        anotherCard: await run(p => p.click(p.second.toggle)),
    }));
})();
