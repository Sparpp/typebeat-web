import { preferences } from './preferences.js';

// The game's files between visits (see Framework/Browser/BrowserStorage.cs): IndexedDB holds each file
// under its path; the page restores them into the runtime's in-memory file system before the game starts.
const name = 'typebeat';
const store = 'files';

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
            restore(restore) {
                prefs.restore(restore, new Set());
                return { count: 0, bytes: 0 };
            },
            imports: { storeFile: prefs.save, deleteFile() {} },
        };
    }

    // Ask the browser not to clear the game's data when space runs low.
    navigator.storage?.persist?.().catch(() => {});

    let pending = 0;

    return {
        // Hands every saved file to restore(path, bytes).
        restore(restore) {
            return new Promise((resolve, reject) => {
                const cursor = db.transaction(store, 'readonly').objectStore(store).openCursor();
                const present = new Set();
                let count = 0, bytes = 0;
                cursor.onsuccess = () => {
                    const entry = cursor.result;
                    if (!entry) {
                        prefs.restore(restore, present);
                        return resolve({ count, bytes });
                    }
                    if (entry.key.endsWith('.ini')) present.add(entry.key);
                    const data = entry.value instanceof Uint8Array ? entry.value : new Uint8Array(entry.value);
                    restore(entry.key, data);
                    count++;
                    bytes += data.length;
                    entry.continue();
                };
                cursor.onerror = () => reject(cursor.error);
            });
        },

        get pending() { return pending; },

        imports: {
            storeFile(path, view) {
                const data = view.slice();
                prefs.save(path, data);
                pending++;
                const transaction = db.transaction(store, 'readwrite');
                transaction.objectStore(store).put(data, path);
                transaction.oncomplete = () => pending--;
                transaction.onabort = () => {
                    pending--;
                    console.error(`Could not save ${path}`, transaction.error);
                };
            },
            deleteFile(path) {
                db.transaction(store, 'readwrite').objectStore(store).delete(path);
            },
        },
    };
}
