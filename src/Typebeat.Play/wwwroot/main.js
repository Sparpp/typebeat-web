// Loads the type!beat client in the page: the .NET runtime with the game's own assemblies, the game's
// resources, then the game itself on the browser host (Framework/Browser), driven by animation frames.
import { createGL } from './gl.js';
import { createAudio } from './audio.js';
import { createHost } from './host.js';
import { mountSongs } from './songs.js';
import { openStorage } from './storage.js';

const canvas = document.querySelector('canvas');
const loading = document.querySelector('#loading');
const status = loading.querySelector('.status');
const bar = loading.querySelector('progress');
const base = new URL('.', import.meta.url);

function fail(error) {
    console.error(error, error?.stack);
    loading.hidden = false;
    loading.classList.add('failed');
    loading.classList.remove('ready');
    if (startButton) startButton.hidden = true;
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

const startButton = document.getElementById('start-game');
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
let selection = { set: id('set'), diff: id('diff') };
let client, hideMessage, start;
const gesture = new Promise(resolve => { start = resolve; });

async function openSong(choice) {
    if (!choice.set || !client) return;
    clearTimeout(hideMessage);
    if (message) {
        message.hidden = false;
        message.textContent = choice.title ? 'Opening ' + choice.title + '…' : 'Opening song…';
    }
    let opened = false;
    try {
        opened = await client.OpenBeatmap(choice.set, choice.diff);
    } catch (error) {
        console.error(error);
    }
    if (!message || choice !== selection) return;
    message.hidden = opened;
    if (!opened) {
        message.textContent = 'Could not open this song. Choose another or try again.';
        hideMessage = setTimeout(() => { message.hidden = true; }, 6000);
    }
}

mountSongs((set, diff, title) => {
    selection = { set, diff, title };
    if (client) {
        canvas.focus({ preventScroll: true });
        openSong(selection);
    } else {
        status.textContent = 'Loading ' + title + '…';
        start();
    }
});

function waitForClick() {
    loading.classList.add('ready');
    bar.hidden = true;
    if (startButton) {
        status.textContent = '';
        startButton.textContent = selection.set ? 'Open song' : 'Start game';
        startButton.hidden = false;
    } else status.textContent = 'Click anywhere to start';
    const click = event => {
        if (!event.target.closest('.open-songs')) start();
    };
    const key = event => {
        if (['Enter', 'Space'].includes(event.code) && event.target === document.body) start();
    };
    loading.addEventListener('click', click);
    document.addEventListener('keydown', key);
    return gesture.then(() => {
        loading.removeEventListener('click', click);
        document.removeEventListener('keydown', key);
        if (startButton) startButton.hidden = true;
    });
}

try {
    status.textContent = 'Loading type!beat';
    const { dotnet } = await import(new URL('_framework/dotnet.js', base).href);
    const storage = openStorage();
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

    // For diagnostics in the browser console.
    globalThis.typebeat = { runtime, audio };

    runtime.setModuleImports('gl', gl);
    runtime.setModuleImports('audio', audio);
    runtime.setModuleImports('host', host.imports);

    // The player's files from earlier visits go back into the runtime's file system first.
    const saved = await storage;
    runtime.setModuleImports('storage', saved.imports);
    const restored = await saved.restore((path, data) => browser.BrowserStorage.Restore(path, data));
    if (restored.count) console.log(`Restored ${restored.count} files (${(restored.bytes / 1048576).toFixed(1)} MB).`);
    const sync = () => { try { browser.BrowserStorage.Sync(); } catch (error) { console.error(error); } };
    addEventListener('pagehide', sync);
    document.addEventListener('visibilitychange', () => document.visibilityState === 'hidden' && sync());

    browser.BrowserResources.AddGamePack(core);
    browser.BrowserShaders.AddPack(shaders);

    const { Typebeat } = await runtime.getAssemblyExports('Typebeat.Play.dll');
    for (const [name, data] of files)
        Typebeat.Play.Program.InstallDictionary(name, data);
    files.length = 0; // the shared managed arrays now own the dictionary

    // Browsers only let a page make sound after the player interacts with it.
    await waitForClick();
    audio.resume?.();
    loading.classList.remove('ready');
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

    Typebeat.Play.Program.Boot(location.origin);
    loading.hidden = true;
    client = Typebeat.Play.Program;
    if (!document.querySelector('dialog[open]')) canvas.focus({ preventScroll: true });

    // What only some screens use arrives in the background.
    fetchBytes('packs/extra.pack', 'extra').then(pack => browser.BrowserResources.AddGamePack(pack)).catch(console.warn);

    openSong(selection);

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
