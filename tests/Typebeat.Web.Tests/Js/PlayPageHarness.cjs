// Runs the browser client's main.js with everything it loads replaced by the least it needs, to see what the page says
// of a game that does not start and of one that ends while it runs, and when it shows its invitation. The replacements sit beside a copy of the script.
'use strict';
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const assert = require('node:assert/strict');
const { pathToFileURL } = require('node:url');

const main = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/main.js');

class Element extends EventTarget {
    constructor() {
        super();
        this.children = {};
        this.classes = new Set();
        this.classList = { add: name => this.classes.add(name), remove: name => this.classes.delete(name) };
        this.style = {};
        this.dataset = {};
        this.hidden = false;
        this.textContent = '';
        this.clientWidth = 800;
        this.clientHeight = 600;
    }
    querySelector(selector) { return this.children[selector] ??= new Element(); }
    focus() { }
}

const quiet = { error: console.error };
let copies = 0;

// Opens the page. `game` says what the game does: Boot(), and Frame(number of the frame).
async function open(folder, game = {}) {
    const loading = new Element();
    const canvas = new Element();
    const status = loading.querySelector('.status');
    const invitation = Object.assign(new Element(), { hidden: true });
    const page = { loading, status, invitation, said: () => status.textContent, imports: {} };
    let frames = 0;
    let queued = [];

    global.location = { href: 'https://x/play', search: '', pathname: '/play', origin: 'https://x', replace() { } };
    global.matchMedia = () => ({ matches: false, addEventListener() { } });
    global.addEventListener = () => { };
    global.window = global;
    window.self = window.top = window;
    global.requestAnimationFrame = callback => { queued.push(callback); };
    global.setInterval = () => 0;
    global.document = Object.assign(new EventTarget(), {
        body: new Element(), documentElement: new Element(), visibilityState: 'visible',
        getElementById: id => id === 'discord-invitation' ? invitation : null,
        querySelector: selector => selector === '#loading' ? loading : canvas,
    });
    const program = {
        InstallDictionary() { }, SaveSettings() { }, AddSongs() { }, OpenBeatmap: async () => true,
        Boot: () => game.Boot?.(),
    };
    const browser = {
        BrowserWindow: { Frame: () => game.Frame?.(++frames) },
        BrowserResources: { AddGamePack() { } }, BrowserShaders: { AddPack() { } }, BrowserStorage: { Sync() { } },
    };
    global.fakes = {
        host: { scale: () => 1, imports: {} },
        runtime: {
            localHeapViewU8: () => new Uint8Array(), runMain: async () => { },
            setModuleImports(name, imports) { page.imports[name] = imports; },
            getAssemblyExports: async name => name === 'Typebeat.Play.dll' ? { Typebeat: { Play: { Program: program } } } : { osu: { Framework: { Platform: { Browser: browser } } } },
        },
    };

    // A module runs once under its name, so every page gets a copy of its own.
    const copy = path.join(folder, `main${++copies}.js`);
    fs.copyFileSync(main, copy);
    await import(pathToFileURL(copy));
    page.frame = () => { const now = queued; queued = []; for (const callback of now) callback(); };
    return page;
}

(async () => {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'play-page-'));
    try {
        fs.mkdirSync(path.join(folder, '_framework'));
        const write = (name, text) => fs.writeFileSync(path.join(folder, name), text);
        write('package.json', '{"type":"module"}');
        write('_framework/dotnet.js', 'const dotnet = { withConfig: () => dotnet, create: async () => fakes.runtime }; export { dotnet };');
        write('packs.js', 'export default {};');
        write('sockets.js', '');
        write('gl.js', 'export const createGL = () => ({ api: {} }); export const reloadWhenLost = () => { };');
        write('audio.js', 'export const createAudio = () => ({});');
        write('host.js', 'export const createHost = () => fakes.host;');
        write('storage.js', 'export const openStorage = async () => ({ imports: {}, restore: async () => ({ count: 0, bytes: 0 }) });');
        write('session.js', 'export const createSession = () => ({ imports: {}, start: async () => null, attach() { } });');
        write('library.js', 'export const createLibrary = () => ({}); export const fetchSongs = async () => []; export const insist = async () => new Uint8Array(); export class Refused extends Error { }');
        console.error = () => { }; // the page tells the developer tools as well

        // Fails while it is being set up, and as it draws for the first time: it never started.
        let page = await open(folder, { Boot() { throw new Error('No ruleset\n   at Somewhere'); } });
        assert.equal(page.said(), 'type!beat could not start. No ruleset');
        assert.equal(page.loading.hidden, false);
        page = await open(folder, { Frame() { throw new Error('No renderer'); } });
        page.frame();
        assert.equal(page.said(), 'type!beat could not start. No renderer');

        // Ends in the middle of a visit: the page says so, once, with the first line of what went wrong.
        page = await open(folder, { Frame(number) { if (number >= 3) throw new Error(`Out of memory in frame ${number}\n   at Somewhere`); } });
        assert.equal(page.loading.hidden, true);
        for (let i = 0; i < 5; i++) page.frame();
        assert.equal(page.said(), 'type!beat has stopped. Out of memory in frame 3');
        assert.equal(page.loading.hidden, false);
        assert(page.loading.classes.has('failed'));

        // The invitation comes with the results of the first cleared map and goes with them. It is asked once in a browser.
        const kept = new Map();
        global.localStorage = { getItem: key => kept.get(key) ?? null, setItem: (key, value) => { kept.set(key, String(value)); } };
        page = await open(folder);
        const { clearedMap } = page.imports.catalog;
        assert.equal(page.invitation.hidden, true);
        clearedMap(true);
        assert.equal(page.invitation.hidden, false);
        assert.deepEqual([...kept], [['tb_discord_nudged', '1']]); // the classic player's note (play.js)
        clearedMap(false);
        assert.equal(page.invitation.hidden, true);
        clearedMap(true);
        assert.equal(page.invitation.hidden, true);

        // Where nothing can be noted down, nothing is asked.
        kept.clear();
        global.localStorage = { getItem: () => null, setItem() { throw new Error('denied'); } };
        page = await open(folder);
        page.imports.catalog.clearedMap(true);
        assert.equal(page.invitation.hidden, true);
    } finally {
        fs.rmSync(folder, { recursive: true, force: true });
    }
    process.stdout.write(JSON.stringify({ ok: true }));
})().catch(error => {
    quiet.error(error);
    process.exit(1);
});
