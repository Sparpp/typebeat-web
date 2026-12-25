// Runs the browser client's main.js where the game cannot start (its runtime is not there), and on a phone, and
// prints where the classic player's link leads and where the phone was sent.
'use strict';
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { execFileSync } = require('node:child_process');

const main = pathToFileURL(path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/main.js'));
const phone = process.argv[3] === 'phone';

if (process.argv[3] === undefined) {
    const run = kind => execFileSync(process.execPath, [__filename, process.argv[2], kind], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
    process.stdout.write(JSON.stringify({ offered: run('computer'), sentTo: run('phone') }));
} else {
    const say = url => { process.stdout.write(String(new URL(url, location.href))); process.exit(0); };
    const element = () => new Proxy({ classList: { add() { }, remove() { }, toggle() { } }, style: {}, dataset: {} }, {
        get: (target, key) => key in target ? target[key] : key === 'querySelector' ? () => element() : () => undefined,
    });
    const link = { href: '/play?classic=1', set hidden(value) { if (!value) say(this.href); } };
    const loading = element();
    loading.querySelector = selector => selector === '.classic-link' ? link : element();

    global.location = { href: 'https://x/play?set=7&diff=9', search: '?set=7&diff=9', pathname: '/play', replace: say };
    global.matchMedia = query => ({ matches: phone && query === '(pointer: coarse)', addEventListener() { } });
    global.addEventListener = () => { };
    global.window = global;
    window.self = window.top = window;
    global.fetch = async () => { throw new TypeError('Failed to fetch'); };
    global.document = {
        body: element(), documentElement: element(), addEventListener() { },
        getElementById: () => null, querySelector: selector => selector === '#loading' ? loading : element(),
    };
    import(main).catch(error => { console.error(error); process.exit(1); });
}
