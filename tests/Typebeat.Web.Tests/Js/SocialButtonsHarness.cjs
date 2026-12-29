// Drives the served wwwroot/js/favourite.js and follow.js over a stand-in profile: two cards of one map and a card of another, and the
// follow button. Prints what each click sent and what the buttons show after the answer.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const read = name => fs.readFileSync(path.join(path.dirname(process.argv[2]), name), 'utf8');
const scripts = [read('favourite.js'), read('follow.js')];

function button(on) {
    const classes = new Set(on ? ['is-on'] : []);
    return {
        name: 'on', value: String(!on), dataset: { followKind: 'user' }, textContent: '', setAttribute() {},
        classList: { toggle: (name, on) => { if (on) classes.add(name); else classes.delete(name); }, contains: name => classes.has(name) },
        state() { return { on: classes.has('is-on'), offers: this.value }; },
    };
}

// answers: what fetch does with the first request, the second, ...
function page(answers) {
    const listeners = [], sent = [], left = [];

    const form = (kind, btn, card) => {
        const node = {
            action: '/' + kind, submit() { left.push('submit'); },
            closest: selector => (selector === '.js-' + kind + '-form' ? node : selector === '.bset-card' || selector === '[data-set-id]' ? card : null),
            querySelector: () => btn,
        };
        return node;
    };

    const cards = ['7', '7', '8'].map(id => {
        const node = { dataset: { setId: id }, heart: button(false), count: { textContent: '0' } };
        node.form = form('fav', node.heart, node);
        node.querySelector = selector => (selector === '[data-fav-btn]' ? node.heart : node.count);
        return node;
    });
    const follow = button(false);
    follow.form = form('follow', follow, null);

    const context = {
        console: { error() {} },
        FormData: class { constructor() { this.fields = {}; } append(name, value) { this.fields[name] = value; } },
        document: {
            addEventListener: (type, listener) => listeners.push(listener),
            querySelector: () => null,
            querySelectorAll: selector => cards.filter(card => selector === '.bset-card[data-set-id="' + card.dataset.setId + '"]'),
        },
        window: { location: { set href(url) { left.push(url); }, reload() { left.push('reload'); } } },
        fetch: (url, options) => {
            sent.push(options.body.fields.on);
            return answers[sent.length - 1]();
        },
    };
    for (const script of scripts) vm.runInNewContext(script, context);

    return {
        cards, follow, sent, left,
        async submit(form) {
            for (const listener of listeners) await listener({ target: form, preventDefault() {} });
        },
        result() {
            return {
                sent, left, cards: cards.map(card => Object.assign(card.heart.state(), { count: card.count.textContent })), follow: follow.state(),
                busy: !!(follow.dataset.busy || cards.some(card => card.heart.dataset.busy)),
            };
        },
    };
}

const json = data => () => Promise.resolve({ ok: true, json: () => Promise.resolve(data) });

(async () => {
    // The heart on the first card, then the one on the map's second card, which is filled as well by now.
    const hearts = page([json({ favourited: true, count: 5 }), json({ favourited: false, count: 4 })]);
    await hearts.submit(hearts.cards[0].form);
    const added = JSON.parse(JSON.stringify(hearts.result()));
    await hearts.submit(hearts.cards[1].form);

    const follow = page([json({ on: true, kind: 'user', followers: 1 }), json({ on: false, kind: 'user', followers: 0 })]);
    await follow.submit(follow.follow.form);
    const followed = JSON.parse(JSON.stringify(follow.result()));
    await follow.submit(follow.follow.form);

    // The connection drops before the answer: once, and for good.
    const lost = () => Promise.reject(new TypeError('Failed to fetch'));
    const dropped = {};
    for (const [name, answers] of Object.entries({
        lostAnswer: [lost, json({ favourited: true, on: true, kind: 'user', count: 5, followers: 1 })],
        offline: [lost, lost],
    })) {
        const heart = page(answers), follow = page(answers);
        await heart.submit(heart.cards[0].form);
        await follow.submit(follow.follow.form);
        dropped[name] = { heart: heart.result(), follow: follow.result() };
    }

    process.stdout.write(JSON.stringify(Object.assign({ added, removed: hearts.result(), followed, unfollowed: follow.result() }, dropped)));
})();
