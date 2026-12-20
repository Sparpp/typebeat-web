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
    const open = indexedDB.open(name, 1);
    open.onupgradeneeded = () => open.result.createObjectStore(store);
    const db = await request(open);

    // Ask the browser not to clear the game's data when space runs low.
    navigator.storage?.persist?.().catch(() => {});

    let pending = 0;

    return {
        // Hands every saved file to restore(path, bytes).
        restore(restore) {
            return new Promise((resolve, reject) => {
                const cursor = db.transaction(store, 'readonly').objectStore(store).openCursor();
                let count = 0, bytes = 0;
                cursor.onsuccess = () => {
                    const entry = cursor.result;
                    if (!entry) return resolve({ count, bytes });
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
