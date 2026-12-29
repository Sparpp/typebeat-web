// The site's songs for the game: the list of them all, what the site says about one of them, and their files (see
// Framework/Browser/BrowserLateFiles.cs and Game/BrowserLibrary.cs). Nothing here is kept in the browser's storage; the
// site says how long the browser may remember an answer.

export class Refused extends Error {
    constructor(address, status, message = `${address} returned ${status}`) {
        super(message);
        this.status = status;
    }
}

function pause(milliseconds, signal) {
    return new Promise((resolve, reject) => {
        const timer = setTimeout(resolve, milliseconds);
        signal?.addEventListener('abort', () => { clearTimeout(timer); reject(signal.reason); }, { once: true });
    });
}

// Runs a download, and runs it again after a moment when the connection or the site failed. An answer which says that
// the visitor cannot have the file stands.
export async function insist(download, signal, attempts = 3) {
    for (let attempt = 1; ; attempt++) {
        try {
            return await download();
        } catch (error) {
            const final = error instanceof Refused && error.status < 500 && error.status !== 429;
            if (signal?.aborted || final || attempt === attempts) throw error;
        }
        await pause(500 * attempt * attempt, signal);
    }
}

// The public answers are asked for without the visitor's cookies, so that every visitor shares the same cached copy.
function options(signedIn, signal, cache = 'default') {
    return { credentials: signedIn ? 'same-origin' : 'omit', signal, cache };
}

/** The bytes at an address. `received` hears how many have come in so far. */
export function getBytes(address, signedIn, signal, received) {
    return insist(async () => {
        const response = await fetch(address, options(signedIn, signal));
        if (!response.ok) throw new Refused(address, response.status);
        if (!response.body) return new Uint8Array(await response.arrayBuffer());

        const chunks = [];
        const reader = response.body.getReader();
        let size = 0;
        for (;;) {
            const { done, value } = await reader.read();
            if (done) break;
            chunks.push(value);
            size += value.length;
            received(size);
        }
        const data = new Uint8Array(size);
        let at = 0;
        for (const chunk of chunks) { data.set(chunk, at); at += chunk.length; }
        return data;
    }, signal);
}

// A picture as the game takes it: its width and height, then its pixels.
async function pixelsOf(encoded, longestSide) {
    const bitmap = await createImageBitmap(new Blob([encoded]));
    try {
        const scale = Math.min(1, longestSide / Math.max(bitmap.width, bitmap.height));
        const width = Math.max(1, Math.round(bitmap.width * scale));
        const height = Math.max(1, Math.round(bitmap.height * scale));
        const surface = document.createElement('canvas');
        surface.width = width;
        surface.height = height;
        const context = surface.getContext('2d', { willReadFrequently: true });
        context.imageSmoothingQuality = 'high';
        context.drawImage(bitmap, 0, 0, width, height);
        const result = new Uint8Array(8 + width * height * 4);
        new Uint32Array(result.buffer, 0, 2).set([width, height]);
        result.set(context.getImageData(0, 0, width, height).data, 8);
        return result;
    } finally {
        bitmap.close();
    }
}

function bytesOf(file) {
    if (file.text !== undefined) return new TextEncoder().encode(file.text);
    return Uint8Array.from(atob(file.data), character => character.charCodeAt(0));
}

/** @param exports the game's BrowserLateFiles */
export function createLibrary(exports) {
    const fetches = new Map();

    return {
        fetchFile(hash, address, signedIn, longestSide) {
            const abort = new AbortController();
            const picture = longestSide > 0;
            fetches.set(hash, abort);

            getBytes(address, signedIn, abort.signal, size => {
                if (fetches.get(hash) === abort) exports.Receiving(hash, size);
            })
                .then(bytes => picture ? pixelsOf(bytes, longestSide) : bytes)
                .catch(error => {
                    if (!abort.signal.aborted) console.warn(`Could not load a song's file: ${error.message}`);
                    return null;
                })
                .then(data => {
                    // No longer wanted, or asked for again since.
                    if (fetches.get(hash) !== abort) return;
                    fetches.delete(hash);
                    exports.Arrived(hash, data, picture);
                });
        },
        cancelFile(hash) {
            fetches.get(hash)?.abort();
            fetches.delete(hash);
        },

        // The charts come inside the answer. They are handed over by themselves, which spares the game from reading
        // them out of the JSON.
        async fetchDocument(address, signedIn, fresh) {
            const song = await insist(async () => {
                const response = await fetch(address, options(signedIn, undefined, fresh ? 'reload' : 'default'));
                if (response.status === 404) return null;
                if (!response.ok) throw new Refused(address, response.status);
                return await response.json();
            });
            if (!song) return null;

            for (const file of song.files) {
                if (file.text === undefined && file.data === undefined) continue;
                exports.Put(file.file.split('.')[0], bytesOf(file));
                delete file.text;
                delete file.data;
            }
            return JSON.stringify(song);
        },
    };
}

/** Every song a visitor can play, a part at a time, as JSON for the game's AddSongs. */
export async function fetchSongs() {
    const { sets } = await insist(async () => {
        const response = await fetch('/play/library', options(false));
        if (!response.ok) throw new Refused('/play/library', response.status);
        return await response.json();
    });

    const parts = [];
    for (let at = 0; at === 0 || at < sets.length; at += 50)
        parts.push(JSON.stringify(sets.slice(at, at + 50)));
    return parts;
}
