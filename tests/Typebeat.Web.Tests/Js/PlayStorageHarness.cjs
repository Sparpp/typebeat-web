const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

const folder = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot');
const url = text => 'data:text/javascript;base64,' + Buffer.from(text).toString('base64');
const read = name => fs.readFileSync(path.join(folder, name), 'utf8');

const game = '/data/typebeat/game.ini';
const song = '/data/typebeat/files/a/aa/' + 'a'.repeat(64);

// What the game hands over: bytes in its own memory, which only a copy can be read from.
const view = text => ({ length: text.length, slice: () => new TextEncoder().encode(text), copyTo() {} });
const invalid = () => Object.assign(new Error('The database connection is closing.'), { name: 'InvalidStateError' });

// One database of the browser, as far as storage.js uses it.
function browser() {
    const files = new Map();
    const state = { files, exists: false, open: true, refuse: false, opened: 0, busy: 0 };

    const answer = (request, result) => {
        setTimeout(() => { request.result = result; request.onsuccess?.(); }, 0);
        return request;
    };
    const connection = () => {
        const mine = ++state.opened;
        state.open = true;
        return {
            createObjectStore() { state.exists = true; },
            transaction() {
                if (!state.open || mine !== state.opened) throw invalid();
                const transaction = {};
                const refuse = state.refuse;
                const changes = [];
                state.busy++;
                setTimeout(() => {
                    state.busy--;
                    if (refuse) {
                        transaction.error = new Error('QuotaExceededError');
                        transaction.onabort?.();
                    } else {
                        changes.forEach(change => change());
                        transaction.oncomplete?.();
                    }
                }, 5);
                transaction.objectStore = () => ({
                    get: key => answer({}, files.get(key)),
                    getAllKeys: () => answer({}, [...files.keys()]),
                    put(data, key) { changes.push(() => files.set(key, data)); },
                    delete(key) { changes.push(() => files.delete(key)); },
                });
                return transaction;
            },
        };
    };

    global.indexedDB = {
        open() {
            const request = {};
            state.busy++;
            setTimeout(() => {
                state.busy--;
                request.result = connection();
                let aborted = false;
                request.transaction = { abort() { aborted = true; } };
                if (!state.exists) request.onupgradeneeded();
                if (aborted) {
                    request.error = new Error('AbortError');
                    request.onerror();
                } else
                    request.onsuccess();
            }, 0);
            return request;
        },
    };
    return state;
}

(async () => {
    const { openStorage } = await import(url(read('storage.js')
        .replace('./song-cache.js', url(read('song-cache.js')))
        .replace('./preferences.js', url(read('preferences.js')))));

    const refused = [];
    const again = []; // of those, whether the write before had failed as well
    let nothing = 0;
    const host = {
        Restore() {}, SetDeferred() {}, Release: () => false,
        NotStored(file, repeated) { refused.push(file); again.push(repeated); }, StoresNothing() { nothing++; },
    };
    const errors = [];
    console.error = (...message) => errors.push(message.join(' '));
    console.warn = () => {};
    global.location = { protocol: 'https:' };
    global.document = { cookie: '' };

    // A browser that keeps no files for the site: the game goes on, with the preferences in the cookie.
    global.indexedDB = { open() { throw new Error('denied'); } };
    const none = await openStorage();
    await none.restore(host);
    none.imports.storeFile(game, view('AudioOffset = -12.0\n'));
    none.imports.storeFile(song, view('song'));
    none.imports.deleteFile(song);
    assert.match(decodeURIComponent(document.cookie), /"AudioOffset":"-12.0"/);
    assert.equal(nothing, 1); // which the game tells the player

    const state = browser();
    const storage = await openStorage();

    // Until everything asked for is done, however long this machine takes for it.
    const settled = async () => {
        const limit = Date.now() + 20000;
        do {
            assert(Date.now() < limit, 'storage never came to rest');
            await new Promise(resolve => setTimeout(resolve, 0));
        } while (storage.pending || state.busy);
    };

    state.files.set(game, new TextEncoder().encode('AudioOffset = 0'));
    state.files.set('/data/typebeat/exports/a.osk', new Uint8Array(1)); // from an earlier version
    const restored = [];
    await storage.restore({ ...host, Restore: file => restored.push(file) });
    assert.deepEqual(restored, [game]);
    storage.imports.storeFile(game, view('AudioOffset = 1'));
    await settled();
    assert.deepEqual([...state.files.keys()], [game]);
    assert.equal(storage.pending, 0);
    assert.equal(nothing, 1);

    // No space left: the game hears which file it still has to save.
    state.refuse = true;
    storage.imports.storeFile(song, view('song'));
    await settled();
    assert.deepEqual(refused, [song]);
    assert(!state.files.has(song));
    state.refuse = false;
    storage.imports.storeFile(song, view('song'));
    await settled();
    assert.equal(new TextDecoder().decode(state.files.get(song)), 'song');
    assert.deepEqual(refused, [song]);

    // It also hears whether that is the second time in a row. One that was stored in between starts anew.
    state.refuse = true;
    for (let i = 0; i < 2; i++) {
        storage.imports.storeFile(song, view('song'));
        await settled();
    }
    assert.deepEqual(again, [false, false, true]);
    state.refuse = false;
    storage.imports.storeFile(song, view('song'));
    await settled();
    refused.splice(1);

    // The browser drops the open connection. What follows is written in order to a new one.
    state.open = false;
    storage.imports.storeFile(game, view('AudioOffset = 2'));
    storage.imports.deleteFile(song);
    storage.imports.storeFile(game, view('AudioOffset = 3'));
    await settled();
    assert.equal(state.opened, 2);
    assert.equal(new TextDecoder().decode(state.files.get(game)), 'AudioOffset = 3');
    assert(!state.files.has(song));
    assert.deepEqual(refused, [song]);

    // The visitor cleared the site's data: nothing is put there again.
    state.open = false;
    state.exists = false;
    state.files.clear();
    storage.imports.storeFile(game, view('AudioOffset = 4'));
    storage.imports.deleteFile(song);
    await settled();
    assert.deepEqual([...state.files.keys()], []);
    assert.equal(state.exists, false);
    assert.deepEqual(refused, [song, game]);
    assert.equal(storage.pending, 0);

    console.log(JSON.stringify({ ok: true }));
})().catch(error => { process.stderr.write(String(error.stack)); process.exitCode = 1; });
