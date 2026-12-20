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

export async function openStorage() {
    const prefs = preferences();
    let db;
    try {
        const open = indexedDB.open(name, 1);
        open.onupgradeneeded = () => open.result.createObjectStore(store);
        db = await request(open);
    } catch (error) {
        console.warn('Game file storage unavailable', error);
        return {
            restore(host) {
                prefs.restore(host.Restore, new Set());
                return { count: 0, bytes: 0 };
            },
            imports: { storeFile: prefs.save, deleteFile() {}, selectSong() {}, release() {}, async loadSong() { return false; } },
        };
    }

    // Ask the browser not to clear the game's data when space runs low.
    navigator.storage?.persist?.().catch(() => {});

    let pending = 0;

    const cache = songCache(paths => {
        const files = db.transaction(store, 'readonly').objectStore(store);
        return Promise.all(paths.map(path => request(files.get(path)).then(bytesOf)));
    });

    return {
        async restore(host) {
            // A value cursor would copy every audio file into JS even if we skip
            // the C# restore. Read keys and the library snapshot first instead.
            const files = db.transaction(store, 'readonly').objectStore(store);
            const realm = '/data/typebeat/client.realm';
            const [keys, snapshot] = await Promise.all([request(files.getAllKeys()), request(files.get(realm)).then(bytesOf)]);
            const skip = cache.initialise(host, snapshot, keys);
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
                const transaction = db.transaction(store, 'readwrite');
                transaction.objectStore(store).put(data, path);
                transaction.oncomplete = () => {
                    pending--;
                    cache.committed(path, data);
                };
                transaction.onabort = () => {
                    pending--;
                    console.error(`Could not save ${path}`, transaction.error);
                };
            },
            deleteFile(path) {
                cache.remove(path);
                db.transaction(store, 'readwrite').objectStore(store).delete(path);
            },
        },
    };
}
