import { songCache } from './song-cache.js';
import { preferences } from './preferences.js';

// The game's files between visits (see Framework/Browser/BrowserStorage.cs): IndexedDB holds each file
// under its path. Restore settings and the library first, then song files on selection.
const name = 'typebeat';
const store = 'files';

function bytesOf(value) {
    return value instanceof ArrayBuffer ? new Uint8Array(value) : value;
}

function request(r) {
    return new Promise((resolve, reject) => {
        r.onsuccess = () => resolve(r.result);
        r.onerror = () => reject(r.error);
    });
}

async function connect(create) {
    const open = indexedDB.open(name, 1);
    open.onupgradeneeded = () => create ? open.result.createObjectStore(store) : open.transaction.abort();
    return await request(open);
}

export async function openStorage() {
    const prefs = preferences();
    let db;
    try {
        db = await connect(true);
    } catch (error) {
        console.warn('Game file storage unavailable', error);
        return {
            restore(host) {
                host.StoresNothing();
                prefs.restore(host.Restore, new Set());
                return { count: 0, bytes: 0 };
            },
            imports: { storeFile: prefs.save, deleteFile() {}, selectSong() {}, release() {}, async loadSong() { return false; } },
        };
    }

    // Ask the browser not to clear the game's data when space runs low.
    navigator.storage?.persist?.().catch(() => {});

    let pending = 0;
    let connecting;
    let game;
    const refused = new Set(); // the files whose last write failed

    // The browser can close the database under the open page. It is opened again then, but not made anew: when it is gone,
    // the visitor cleared it, and the files that were still to be written would be half of a library.
    function reconnect() {
        return connecting ??= connect(false).then(opened => { db = opened; }).finally(() => { connecting = undefined; });
    }

    // Runs `use` on the stored files: right away when the database is open, since the page may be about to go.
    function withFiles(mode, use) {
        if (!connecting) {
            try {
                return Promise.resolve(use(db.transaction(store, mode)));
            } catch (error) {
                if (error.name !== 'InvalidStateError') return Promise.reject(error);
            }
        }
        return reconnect().then(() => use(db.transaction(store, mode)));
    }

    const cache = songCache(paths => withFiles('readonly', transaction => {
        const files = transaction.objectStore(store);
        return Promise.all(paths.map(path => request(files.get(path)).then(bytesOf)));
    }));

    function deleteFile(path) {
        cache.remove(path);
        withFiles('readwrite', transaction => { transaction.objectStore(store).delete(path); })
            .catch(error => console.error(`Could not remove ${path}`, error));
    }

    return {
        async restore(host) {
            game = host;
            // A value cursor would copy every audio file into JS even if we skip
            // the C# restore. Read keys and the library snapshot first instead.
            const files = db.transaction(store, 'readonly').objectStore(store);
            const realm = '/data/typebeat/client.realm';
            const [keys, snapshot] = await Promise.all([request(files.getAllKeys()), request(files.get(realm)).then(bytesOf)]);
            const skip = cache.initialise(host, snapshot, keys);
            // What was exported (skins, replays) went to the player as a download. Earlier versions kept it here as well.
            for (const path of keys.filter(path => path.startsWith('/data/typebeat/exports/'))) {
                skip.add(path);
                deleteFile(path);
            }
            const present = new Set();
            let bytes = 0;
            const eager = db.transaction(store, 'readonly').objectStore(store);
            await Promise.all(keys.filter(path => !skip.has(path)).map(async path => {
                const data = path === realm ? snapshot : bytesOf(await request(eager.get(path)));
                if (!data) return;
                host.Restore(path, data);
                present.add(path);
                bytes += data.byteLength;
            }));
            prefs.restore(host.Restore, present);
            return { count: present.size, bytes };
        },

        get pending() { return pending; },

        imports: {
            loadSong: cache.loadSong,
            selectSong: cache.selectSong,
            release: () => queueMicrotask(cache.release),
            storeFile(path, view) {
                const data = view.slice();
                prefs.save(path, data);
                cache.writing(path);
                pending++;
                withFiles('readwrite', transaction => new Promise((resolve, reject) => {
                    transaction.oncomplete = resolve;
                    transaction.onabort = () => reject(transaction.error);
                    transaction.objectStore(store).put(data, path);
                }))
                    .then(() => {
                        refused.delete(path);
                        cache.committed(path, data);
                    }, error => {
                        console.error(`Could not save ${path}`, error);
                        game.NotStored(path, refused.has(path));
                        refused.add(path);
                    })
                    .finally(() => { pending--; });
            },
            deleteFile,
        },
    };
}
