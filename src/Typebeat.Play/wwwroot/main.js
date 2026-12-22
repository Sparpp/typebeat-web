// Loads the type!beat client in the page: the .NET runtime with the game's own assemblies, the game's
// resources, then the game itself on the browser host (Framework/Browser), driven by animation frames.
import { createGL } from './gl.js';
import { createAudio } from './audio.js';
import { createHost } from './host.js';
import { openStorage } from './storage.js';
import { createSession } from './session.js';

// The game is typed with key presses, which the on-screen keyboard of a phone or a tablet does not send. The
// classic player reads what it writes instead, so they get that one, with the same map.
if (matchMedia('(pointer: coarse)').matches) {
    const classic = new URL(location.href);
    classic.searchParams.set('classic', '1');
    location.replace(classic);
    await new Promise(() => { }); // nothing else is to load while the browser leaves
}

const canvas = document.querySelector('canvas');
const loading = document.querySelector('#loading');
const status = loading.querySelector('.status');
const bar = loading.querySelector('progress');
const base = new URL('.', import.meta.url);

function fail(error) {
    console.error(error, error?.stack);
    loading.hidden = false;
    loading.classList.add('failed');
    const classic = loading.querySelector('.classic-link');
    if (classic) classic.hidden = false;
    status.textContent = `type!beat could not start. ${String(error?.message ?? error).split('\n')[0]}`;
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

async function fetchBytes(path, key) {
    const response = await fetch(new URL(path, base));
    if (!response.ok) throw new Error(`Could not download ${path} (${response.status}).`);
    const total = Number(response.headers.get('content-length')) || 0;
    if (!response.body) return new Uint8Array(await response.arrayBuffer());

    // content-length is the compressed size when the server compresses, so collect chunks.
    const chunks = [];
    const reader = response.body.getReader();
    let size = 0;
    for (;;) {
        const { done, value } = await reader.read();
        if (done) break;
        chunks.push(value);
        size += value.length;
        report(key, Math.min(size, total || size), total || size);
    }
    const data = new Uint8Array(size);
    let at = 0;
    for (const chunk of chunks) { data.set(chunk, at); at += chunk.length; }
    report(key, size, size);
    return data;
}

const message = document.getElementById('song-status');
const fullscreen = document.getElementById('game-fullscreen');
if (window.self !== window.top) document.body.classList.add('embedded');
if (fullscreen && document.fullscreenEnabled) {
    fullscreen.hidden = false;
    fullscreen.onclick = () => document.documentElement.requestFullscreen().catch(console.warn);
}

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

async function openSong(client) {
    if (!set) return;
    songStatus('Opening song…');
    let opened = false;
    try {
        opened = await client.OpenBeatmap(set, id('diff'));
    } catch (error) {
        console.error(error);
    }
    songStatus(opened ? '' : 'Could not open this song. Try again from Beatmaps.', true);
}

// Fetch only the site's playable metadata. The native carousel requests a package
// through the normal game downloader when the player makes a selection.
async function loadCatalog(client) {
    let next = '/beatmapsets?mode=play';
    const seen = new Set();
    while (next) {
        const url = new URL(next, location.origin);
        if (url.origin !== location.origin || seen.has(url.href)) throw new Error('Invalid song catalog cursor');
        seen.add(url.href);
        const response = await fetch(url);
        if (!response.ok) throw new Error(`Song catalog returned ${response.status}`);
        const page = await response.json();
        next = page.next;
        client.AddSongs(JSON.stringify(page.songs), !next);
    }
}

try {
    status.textContent = 'Loading type!beat';
    const { dotnet } = await import(new URL('_framework/dotnet.js', base).href);
    const storage = openStorage();
    const session = createSession(canvas);
    const signedIn = session.start();
    const corePack = fetchBytes('packs/core.pack', 'core');
    const dictionary = Promise.all(['char.bin', 'matrix.bin', 'sys.dic', 'unk.dic'].map(async name => {
        const compressed = await fetchBytes('packs/' + name + '.pack', name);
        const stream = new Blob([compressed]).stream().pipeThrough(new DecompressionStream('gzip'));
        return [name, new Uint8Array(await new Response(stream).arrayBuffer())];
    }));
    const shaderPack = fetchBytes('packs/shaders.pack', 'shaders');

    const runtimeTask = dotnet
        .withConfig({ onDownloadResourceProgress: (done, total) => report('runtime', done, total) })
        .create();

    const [runtime, core, shaders, files] = await Promise.all([runtimeTask, corePack, shaderPack, dictionary]);
    const heap = () => runtime.localHeapViewU8();
    const { api: gl } = createGL(canvas, heap);

    const framework = await runtime.getAssemblyExports('osu.Framework.dll');
    const browser = framework.osu.Framework.Platform.Browser;
    const audio = createAudio(browser.WebAudio);
    const host = createHost(canvas, { window: browser.BrowserWindow, clipboard: browser.BrowserClipboard, files: browser.BrowserFiles });

    runtime.setModuleImports('catalog', { songStatus });
    runtime.setModuleImports('session', session.imports);
    runtime.setModuleImports('gl', gl);
    runtime.setModuleImports('audio', audio);
    runtime.setModuleImports('host', host.imports);

    // Restore preferences and library metadata before boot. Cached songs stay in IndexedDB.
    const saved = await storage;
    runtime.setModuleImports('storage', saved.imports);
    const restored = await saved.restore(browser.BrowserStorage);
    if (restored.count) console.log(`Restored ${restored.count} files (${(restored.bytes / 1048576).toFixed(1)} MB).`);
    browser.BrowserResources.AddGamePack(core);
    browser.BrowserShaders.AddPack(shaders);

    const { Typebeat } = await runtime.getAssemblyExports('Typebeat.Play.dll');
    if (Typebeat.Play.Program.AutomationState) globalThis.typebeat = { runtime }; // for tests/BrowserSmoke
    for (const [name, data] of files)
        Typebeat.Play.Program.InstallDictionary(name, data);
    files.length = 0; // the shared managed arrays now own the dictionary

    status.textContent = 'Starting';

    // Main does nothing, but running it makes Typebeat.Play the entry assembly, as on desktop.
    await runtime.runMain();

    const size = () => {
        const scale = host.scale();
        const width = Math.max(1, Math.round(canvas.clientWidth * scale));
        const height = Math.max(1, Math.round(canvas.clientHeight * scale));
        if (canvas.width !== width || canvas.height !== height) {
            canvas.width = width;
            canvas.height = height;
        }
        return scale;
    };
    size();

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
    fetchBytes('packs/extra.pack', 'extra').then(pack => browser.BrowserResources.AddGamePack(pack)).catch(console.warn);

    loadCatalog(Typebeat.Play.Program).catch(error => {
        console.warn(error);
        songStatus('Some songs could not be listed. Reload to try again.', true);
    });
    openSong(Typebeat.Play.Program);

    const gameWindow = browser.BrowserWindow;
    let stopped = false;
    const frame = () => {
        if (stopped) return;
        try {
            const scale = size();
            gameWindow.Frame(canvas.width, canvas.height, scale);
        } catch (error) {
            stopped = true;
            fail(error);
            return;
        }
        requestAnimationFrame(frame);
    };
    requestAnimationFrame(frame);
} catch (error) {
    fail(error);
}
