// Drives the served wwwroot/js/play.js through one play with a stand-in page, player and network, and prints what was sent and
// what the results card was told when requests got lost on the way. Pauses pass at once and are written down.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const settle = async () => { for (let i = 0; i < 200; i++) await new Promise(resolve => setImmediate(resolve)); };
const element = () => ({ hidden: false, innerHTML: '', dataset: {}, clicks: [], addEventListener(type, listener) { if (type === 'click') this.clicks.push(listener); } });
const lost = 'lost', used = { status: 422, data: { error: 'invalid token' } };
const token = id => ({ status: 200, data: { id } });
const stored = { status: 200, data: { ranked: false, position: 4, board: 'unranked' } };

// `answers` are what /play/token and /play/submit give, in turn; the last one is given for good.
async function play(tokens, submits, { again = false, holdPauses = false, signedIn = true } = {}) {
    const elements = { 'tb-picker': element(), 'tb-stage': element(), 'tb-stage-mount': element() };
    const online = new Set(), sent = [], pauses = [], told = [];
    let options;
    const window = {
        TYPEBEAT_PLAY: { signedIn, csrf: 'x', autoPlay: { setId: 7, diffId: 1, status: 'ranked' } },
        TypeBeatCore: { mountPlayer: (_, o) => { options = o; return { destroy() {} }; } },
        addEventListener(type, f) { if (type === 'online') online.add(f); },
        removeEventListener(type, f) { online.delete(f); }
    };
    const answer = given => {
        const a = given.length > 1 ? given.shift() : given[0];
        if (a === lost) throw new Error('network');
        return { ok: a.status < 400, status: a.status, json: async () => { if (!a.data) throw new Error('not JSON'); return a.data; } };
    };
    const fetch = async (url, request) => {
        if (url === '/play/token') return answer(tokens);
        if (url === '/play/submit') { sent.push(JSON.parse(request.body).token); return answer(submits); }
        if (/diffs/.test(url)) return { ok: true, json: async () => ({ diffs: [] }) };
        return { ok: true, text: async () => '', headers: { get: () => null }, arrayBuffer: async () => null };
    };
    vm.runInNewContext(fs.readFileSync(path.join(path.dirname(process.argv[2]), 'play.js'), 'utf8'), {
        window, fetch, console: { error() {} },
        document: { getElementById: id => elements[id] || null },
        setTimeout: (f, ms) => { pauses.push(ms); if (!holdPauses) setImmediate(f); },
        clearTimeout() {}
    });
    await settle();

    const api = { setSubmitStatus: status => told.push(status.text + (status.linkText || '') + (status.textAfter || '')) };
    const results = { passed: true, totalScore: 5, maxCombo: 1, counts: { great: 1, ok: 0, meh: 0 }, statistics: {}, maximumStatistics: {} };
    options.onPlayStart();
    const finished = options.onFinish(results, api);
    await settle();
    const waiting = { sent: sent.length, told: told[told.length - 1] };
    if (again) options.onPlayStart();
    for (const f of [...online]) f();
    await settle();
    await Promise.race([finished, settle()]);
    return { sent, pauses, waiting, told: told[told.length - 1], listeners: online.size };
}

(async () => {
    const down = { status: 502 }, signedOut = { status: 401, data: { error: 'authentication required' } };
    process.stdout.write(JSON.stringify({
        answered: await play([token(5)], [stored]),
        lostOnce: await play([token(5)], [lost, stored]),
        siteRestarting: await play([token(5)], [down, { status: 503 }, stored]),
        answerLost: await play([token(5)], [lost, used]),
        usedAtOnce: await play([token(5)], [used]),
        guest: await play([], [], { signedIn: false }),
        signedOutBefore: await play([signedOut], [stored]),
        signedOutMeanwhile: await play([token(5)], [signedOut]),
        refused: await play([token(5)], [{ status: 403, data: { error: 'refused' } }]),
        neverBack: await play([token(5)], [lost]),
        siteStaysDown: await play([token(5)], [down]),
        backOnline: await play([token(5)], [lost, stored], { holdPauses: true }),
        playedAgain: await play([token(5), token(6)], [lost, stored], { holdPauses: true, again: true }),
        tokenLost: await play([lost, token(6)], [stored]),
        noToken: await play([lost], [stored])
    }));
})();
