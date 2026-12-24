// Drives the served wwwroot/js/play.js with a stand-in page, network and player, and prints which maps ended up on the stage
// when the player leaves a map that is still loading, and where the list of maps is opened again.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const settle = () => new Promise(resolve => setImmediate(() => setImmediate(resolve)));
const element = () => ({ hidden: false, innerHTML: '', dataset: {}, clicks: [], addEventListener(type, listener) { if (type === 'click') this.clicks.push(listener); } });

function page(autoPlay) {
    const picker = element(), stage = element(), mount = element(), close = element(), waiting = {}, mounted = [], scrolls = [];
    stage.hidden = true;
    const elements = { 'tb-picker': picker, 'tb-stage': stage, 'tb-stage-mount': mount, 'tb-close': close };
    const window = { TYPEBEAT_PLAY: { autoPlay }, scrollY: 0, scrollTo: (x, y) => { if (!picker.hidden) scrolls.push(y); }, TypeBeatCore: { mountPlayer: (_, options) => { mounted.push(options.title); return { destroy() { mounted.splice(mounted.indexOf(options.title), 1); } }; } } };
    const answers = {
        diffs: { ok: true, json: async () => ({ diffs: [{ id: 1 }] }) },
        osu: { ok: true, text: async () => '', headers: { get: () => null } },
        audio: { ok: true, arrayBuffer: async () => null }
    };
    // Every request waits for the test to answer it, by "<map> <what>".
    const fetch = url => new Promise((resolve, reject) => {
        const [, map, what] = /\/play\/map\/(\d+)\/(\w+)/.exec(url);
        waiting[`${map} ${what}`] = ok => (ok ? resolve(answers[what]) : reject(new Error('lost')));
    });
    vm.runInNewContext(fs.readFileSync(path.join(path.dirname(process.argv[2]), 'play.js'), 'utf8'),
        { window, document: { getElementById: id => elements[id] || null }, fetch, console: { error() {} } });

    const names = map => ({ 'data-set-id': String(map), 'data-title': `map ${map}`, 'data-artist': '', 'data-status': 'ranked' });
    return {
        pick: map => picker.clicks.forEach(click => click({ target: { closest: () => ({ getAttribute: name => names(map)[name] }) }, preventDefault() {} })),
        scroll: y => { window.scrollY = y; },
        scrolls,
        close: () => close.clicks.forEach(click => click()),
        answer: async (map, what, ok = true) => { waiting[`${map} ${what}`](ok); await settle(); },
        state: () => ({ mounted: [...mounted], stage: !stage.hidden, error: mount.innerHTML.includes('role="alert"') })
    };
}

const chosen = async (p, map) => { p.pick(map); await p.answer(map, 'diffs'); await p.answer(map, 'osu'); };

(async () => {
    const results = {};
    let p = page();
    await chosen(p, 7); await p.answer(7, 'audio');
    results.played = p.state();

    p = page();
    await chosen(p, 7); p.close(); await p.answer(7, 'audio');
    results.closed = p.state();

    p = page();
    p.pick(7); p.close(); await p.answer(7, 'diffs');
    results.closedBeforeTheDifficulties = p.state();

    p = page();
    await chosen(p, 7); p.close(); await chosen(p, 8); await p.answer(8, 'audio'); await p.answer(7, 'audio');
    results.anotherPicked = p.state();

    p = page();
    await chosen(p, 7); p.close(); await chosen(p, 8); await p.answer(8, 'audio'); await p.answer(7, 'audio', false);
    results.anotherPickedThenTheFirstFailed = p.state();

    p = page();
    await chosen(p, 7); await p.answer(7, 'audio', false);
    results.failed = p.state();

    p = page();
    p.scroll(3000); await chosen(p, 7); await p.answer(7, 'audio'); p.scroll(120); p.close();
    results.backToTheList = p.scrolls;

    p = page({ setId: 9 });
    await p.answer(9, 'diffs'); await p.answer(9, 'osu'); await p.answer(9, 'audio'); p.scroll(120); p.close();
    results.openedByALink = p.scrolls;

    process.stdout.write(JSON.stringify(results));
})();
