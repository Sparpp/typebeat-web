// Loads the type!beat client in the page: the .NET runtime with the game's own assemblies, the game's
// resources, then the game itself on the browser host (Framework/Browser), driven by animation frames.
import './sockets.js';
import { createGL, reloadWhenLost } from './gl.js';
import { createAudio } from './audio.js';
import { createHost } from './host.js';
import { openStorage } from './storage.js';
import { createSession } from './session.js';
import { createLibrary, fetchSongs, insist, Refused } from './library.js';

// The game is typed with key presses, which the on-screen keyboard of a phone or a tablet does not send. The
// classic player reads what it writes instead, so they get that one, with the same map.
const classicUrl = new URL(location.href);
classicUrl.searchParams.set('classic', '1');
if (matchMedia('(pointer: coarse)').matches) {
    location.replace(classicUrl);
    await new Promise(() => { }); // nothing else is to load while the browser leaves
}

const canvas = document.querySelector('canvas');
const loading = document.querySelector('#loading');
const status = loading.querySelector('.status');
const bar = loading.querySelector('progress');
const base = new URL('.', import.meta.url);

// The game did not start, or it ended while it was running.
function fail(error, running = false) {
    console.error(error, error?.stack);
    loading.hidden = false;
    loading.classList.add('failed');
    const classic = loading.querySelector('.classic-link');
    if (classic) {
        classic.href = classicUrl;
        classic.hidden = false;
    }
    status.textContent = `${running ? 'type!beat has stopped.' : 'type!beat could not start.'} ${String(error?.message ?? error).split('\n')[0]}`;
    bar.hidden = true;
}

// Download progress across the runtime's files and the resource packs.
const progress = new Map();
function report(key, done, total) {
    progress.set(key, [done, total]);
    let d = 0, t = 0;
    for (const [a, b] of progress.values()) { d += a; t += b; }
    bar.max = t || 1;
    bar.value = d;
}

// Packs are compressed and asked for by the version of their content (stage.py), so the browser keeps them until they change.
// One that breaks off is asked for again for half a minute, and the browser goes on from the part it has.
let packVersions;
function fetchPack(name) {
    const path = `packs/${name}.pack`;
    return insist(async () => {
        const response = await fetch(new URL(`${path}?v=${packVersions[name]}`, base));
        if (!response.ok) throw new Refused(path, response.status, `Could not download ${path} (${response.status}).`);
        const total = Number(response.headers.get('content-length')) || 0;
        let received = 0;
        const counted = new TransformStream({
            transform(chunk, controller) {
                received += chunk.length;
                report(name, received, Math.max(received, total));
                controller.enqueue(chunk);
            },
        });
        const unpacked = response.body.pipeThrough(counted).pipeThrough(new DecompressionStream('gzip'));
        return new Uint8Array(await new Response(unpacked).arrayBuffer());
    }, undefined, 6);
}

// Extract only the TBPK header bytes so BrowserResources can index a pack while the payload stays in JS.
function packHeader(pack) {
    const view = new DataView(pack.buffer, pack.byteOffset, pack.byteLength);
    const count = view.getInt32(4, true);
    let pos = 8;
    for (let i = 0; i < count; i++) {
        const nameLen = view.getUint16(pos, true);
        pos += 2 + nameLen + 4;
    }
    return pack.subarray(0, pos);
}

const message = document.getElementById('song-status');
const fullscreen = document.getElementById('game-fullscreen');
if (window.self !== window.top) document.body.classList.add('embedded');
if (fullscreen && document.fullscreenEnabled) {
    fullscreen.hidden = false;
    fullscreen.onclick = () => document.documentElement.requestFullscreen().catch(console.warn);
}

// The invitation to the website's Discord comes with the results of the first map the player clears in this browser and goes
// with them. The classic player has it as well (play.js), with the same note that it was shown.
const invitation = document.getElementById('discord-invitation');
function clearedMap(shown) {
    if (!invitation) return;
    invitation.hidden = true;
    if (!shown) return;
    try {
        if (localStorage.getItem('tb_discord_nudged')) return;
        localStorage.setItem('tb_discord_nudged', '1');
    } catch { return; } // a browser that stores nothing would be asked every time
    invitation.hidden = false;
}
// The game keeps the keyboard when the invitation is clicked.
invitation?.addEventListener('mousedown', event => event.preventDefault());

const query = new URLSearchParams(location.search);
function id(key) {
    const value = query.get(key);
    return /^\d+$/.test(value) && Number(value) <= 2147483647 ? Number(value) : 0;
}
const set = id('set');
let statusTimer;
function songStatus(text, temporary = false) {
    if (!message) return;
    clearTimeout(statusTimer);
    message.textContent = text;
    message.hidden = !text;
    if (temporary) statusTimer = setTimeout(() => { message.hidden = true; }, 6000);
}

async function openSong(client, listed) {
    if (!set) return;
    songStatus('Opening song…');
    let opened = false;
    try {
        await listed;
        opened = await client.OpenBeatmap(set, id('diff'));
    } catch (error) {
        console.error(error);
    }
    songStatus(opened ? '' : 'Could not open this song. Try again from Beatmaps.', true);
}

// Every song of the site is in the game's song select from the start. Its files follow when it is picked.
async function loadSongs(client, songs) {
    const parts = await songs;
    for (const [index, part] of parts.entries()) {
        client.AddSongs(part, index === parts.length - 1);
        await new Promise(requestAnimationFrame);
    }
}

try {
    status.textContent = 'Loading type!beat';
    let dotnet;
    [{ dotnet }, { default: packVersions }] = await Promise.all(['_framework/dotnet.js', 'packs.js'].map(file => import(new URL(file, base).href)));
    const storage = openStorage();
    const session = createSession(canvas);
    const signedIn = session.start();
    const songs = fetchSongs();
    songs.catch(() => { }); // told once the game is up
    const gamePacks = ['core', 'fonts', 'samples'].map(fetchPack);
    // Download & decompress IPAdic files sequentially to minimize peak JS memory, and keep them
    // in JS memory until a Japanese lyric lookup actually requests them into WebAssembly.
    const dictionary = (async () => {
        const map = new Map();
        for (const name of ['char.bin', 'unk.dic', 'matrix.bin', 'sys.dic'])
            map.set(name, await fetchPack(name));
        return map;
    })();
    const shaderPack = fetchPack('shaders');

    // Warm up Mono's jiterpreter much faster for a 60fps game loop (defaults wait for 5000 hits,
    // which takes ~83s for per-frame methods) and raise trace/table caps for osu-framework's footprint.
    const runtimeTask = dotnet
        .withConfig({
            onDownloadResourceProgress: (done, total) => report('runtime', done, total),
            runtimeOptions: [
                '--jiterpreter-minimum-trace-hit-count=250',
                '--jiterpreter-minimum-trace-value=12',
                '--jiterpreter-jit-call-hit-count=100',
                '--jiterpreter-interp-entry-hit-count=100',
                '--jiterpreter-table-size=16384',
                '--jiterpreter-wasm-bytes-limit=33554432',
            ],
        })
        .create();

    const [runtime, shaders, files, ...packs] = await Promise.all([runtimeTask, shaderPack, dictionary, ...gamePacks]);
    const heap = () => runtime.localHeapViewU8();
    const { api: gl, software } = createGL(canvas, heap);
    reloadWhenLost(canvas);

    const framework = await runtime.getAssemblyExports('osu.Framework.dll');
    const browser = framework.osu.Framework.Platform.Browser;
    const audio = createAudio(browser.WebAudio);
    const host = createHost(canvas, { window: browser.BrowserWindow, clipboard: browser.BrowserClipboard, files: browser.BrowserFiles, software });

    const jsPacks = [];
    const registerPack = (resources, data) => {
        if (typeof resources.AddGamePackIndex === 'function' && data.byteLength >= 8) {
            const id = jsPacks.length;
            jsPacks.push(data);
            resources.AddGamePackIndex(id, packHeader(data));
        } else {
            resources.AddGamePack(data);
        }
    };

    const dictFiles = files;
    runtime.setModuleImports('resources', {
        readPack(packId, offset, dest) {
            const pack = jsPacks[packId];
            if (pack) dest.set(pack.subarray(offset, offset + dest.length));
        },
        dictionaryLength(name) {
            return dictFiles.get(name)?.byteLength ?? 0;
        },
        readDictionary(name, dest) {
            const data = dictFiles.get(name);
            if (!data) return;
            dest.set(data);
            // Once copied into WASM linear memory, free the JS copy.
            dictFiles.delete(name);
        },
    });
    runtime.setModuleImports('catalog', { songStatus, clearedMap });
    runtime.setModuleImports('session', session.imports);
    runtime.setModuleImports('gl', gl);
    runtime.setModuleImports('audio', audio);
    runtime.setModuleImports('library', createLibrary(browser.BrowserLateFiles));
    runtime.setModuleImports('host', host.imports);

    // Restore preferences and library metadata before boot. Cached songs stay in IndexedDB.
    const saved = await storage;
    runtime.setModuleImports('storage', saved.imports);
    const restored = await saved.restore(browser.BrowserStorage);
    if (restored.count) console.log(`Restored ${restored.count} files (${(restored.bytes / 1048576).toFixed(1)} MB).`);
    for (const pack of packs) registerPack(browser.BrowserResources, pack);
    browser.BrowserShaders.AddPack(shaders);

    const { Typebeat } = await runtime.getAssemblyExports('Typebeat.Play.dll');
    if (Typebeat.Play.Program.AutomationState) globalThis.typebeat = { runtime, audio }; // for tests/BrowserSmoke

    status.textContent = 'Starting';

    // Main does nothing, but running it makes Typebeat.Play the entry assembly, as on desktop.
    await runtime.runMain();

    let canvasScale = 1;
    let canvasWidth = 1;
    let canvasHeight = 1;
    let sizeDirty = true;
    const markSizeDirty = () => { sizeDirty = true; };
    window.addEventListener('resize', markSizeDirty, { passive: true });
    document.addEventListener('fullscreenchange', markSizeDirty);
    if (typeof ResizeObserver !== 'undefined') new ResizeObserver(markSizeDirty).observe(canvas);

    const syncSize = () => {
        if (!sizeDirty) return;
        sizeDirty = false;
        const cssW = canvas.clientWidth || window.innerWidth || 1;
        const cssH = canvas.clientHeight || window.innerHeight || 1;
        canvasScale = host.scale(cssW, cssH);
        canvasWidth = Math.max(1, Math.round(cssW * canvasScale));
        canvasHeight = Math.max(1, Math.round(cssH * canvasScale));
        if (canvas.width !== canvasWidth || canvas.height !== canvasHeight) {
            canvas.width = canvasWidth;
            canvas.height = canvasHeight;
        }
    };
    syncSize();

    Typebeat.Play.Program.Boot(location.origin, await signedIn);
    session.attach(Typebeat.Play.Program);
    const sync = () => {
        try {
            Typebeat.Play.Program.SaveSettings();
            browser.BrowserStorage.Sync();
        } catch (error) { console.error(error); }
    };
    addEventListener('pagehide', sync);
    document.addEventListener('visibilitychange', () => document.visibilityState === 'hidden' && sync());

    loading.hidden = true;
    canvas.focus({ preventScroll: true });

    // What only some screens use arrives in the background.
    fetchPack('extra').then(pack => registerPack(browser.BrowserResources, pack)).catch(console.warn);

    const listed = loadSongs(Typebeat.Play.Program, songs).catch(error => {
        console.warn(error);
        songStatus('Some songs could not be listed. Reload to try again.', true);
    });
    openSong(Typebeat.Play.Program, listed);

    const gameWindow = browser.BrowserWindow;
    let running = false;
    let stopped = false;
    const run = () => {
        if (stopped) return;
        try {
            if (sizeDirty) syncSize();
            gameWindow.Frame(canvasWidth, canvasHeight, canvasScale, audio.now?.() ?? 0);
            running = true;
        } catch (error) {
            stopped = true;
            fail(error, running);
        }
    };
    const frame = () => {
        run();
        if (!stopped) requestAnimationFrame(frame);
    };
    requestAnimationFrame(frame);

    // A hidden tab gets no animation frames, so a timer keeps the game going there, as it goes on behind other windows on
    // desktop: a song pauses as the player leaves the tab, and a room can start while they look at another one.
    setInterval(() => { if (document.visibilityState === 'hidden') run(); }, 100);
} catch (error) {
    fail(error);
}
