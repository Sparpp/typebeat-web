// The managed Realm snapshot (Typebeat.Realm/Persistence.cs, format 1) contains
// file references, not the song bytes. Only defer files owned by online sets.
// Local edits, skins and replays may use the same content-addressed file.
export function songIndex(data) {
    const sets = new Map();
    if (!data) return sets;
    const { format, tables } = JSON.parse(new TextDecoder().decode(data));
    if (format !== 1) return sets;

    const files = new Map();
    const shared = new Set();
    const songs = [];
    for (const table of tables) {
        for (const row of table.items) {
            if (table.type === 'typebeat.Game.Models.RealmFile') {
                const hash = row.Hash;
                if (/^[a-f0-9]{64}$/i.test(hash))
                    files.set(row.$id, `/data/typebeat/files/${hash[0]}/${hash.slice(0, 2)}/${hash}`);
            } else if (table.type === 'typebeat.Game.Beatmaps.BeatmapSetInfo'
                && row.OnlineID > 0 && !row.Protected && !row.DeletePending) {
                songs.push(row);
            } else {
                for (const usage of row.Files || []) shared.add(usage.File);
            }
        }
    }
    for (const song of songs) {
        const paths = new Set();
        for (const { File } of song.Files) {
            if (!shared.has(File) && files.has(File)) paths.add(files.get(File));
        }
        if (paths.size) sets.set(song.ID, paths);
    }
    return sets;
}

export function songCache(read) {
    let sets = new Map(), host, active;
    const resident = new Set();
    const stored = new Set();
    const loading = new Map();
    const retiring = new Set();
    const awaitingSelection = new Map();

    function index(data) {
        try {
            sets = songIndex(data);
        } catch (error) {
            // Leave recovery of a damaged or incompatible database to the game.
            console.warn('Cannot index cached songs', error);
            sets = new Map();
        }
    }

    function initialise(storage, snapshot, keys) {
        host = storage;
        index(snapshot);
        const skip = new Set();
        for (const [id, paths] of sets) {
            host.SetDeferred(id, true);
            for (const path of paths) skip.add(path);
        }
        for (const key of keys) if (skip.has(key)) stored.add(key);
        return skip;
    }

    // Release only unchanged, durably stored files, and only after switching
    // songs. Forgetting a file in the runtime must not delete its IndexedDB row.
    function release() {
        if (loading.size) return;
        // Native screen changes are scheduled on the next game frame. Allow
        // that handoff to finish before reclaiming abandoned requests.
        for (const [id, until] of awaitingSelection) {
            if (performance.now() < until) return;
            awaitingSelection.delete(id);
            if (id !== active) retiring.add(id);
        }
        for (const id of retiring) {
            const paths = sets.get(id);
            if (!paths) {
                retiring.delete(id);
                continue;
            }
            if (Array.from(paths).some(path => !stored.has(path))) continue;
            for (const path of paths) {
                if (sets.get(active)?.has(path) || !resident.has(path)) continue;
                if (host.Release(path)) resident.delete(path);
            }
            // Even a set sharing every file with the new selection must
            // request them again once the last active reference is released.
            host.SetDeferred(id, true);
            retiring.delete(id);
        }
    }

    function selectSong(id) {
        if (active && active !== id) retiring.add(active);
        active = id;
        retiring.delete(id);
        awaitingSelection.delete(id);
    }

    async function restore(id) {
        const paths = sets.get(id);
        if (!paths) return false;
        try {
            const needed = Array.from(paths).filter(path => !resident.has(path));
            const files = await read(needed);
            if (files.some(data => !data)) return false;
            for (let i = 0; i < needed.length; i++) {
                const path = needed[i];
                if (resident.has(path)) continue;
                host.Restore(path, files[i]);
                resident.add(path);
            }
            host.SetDeferred(id, false);
            // A newer selection may supersede this one before it is presented.
            if (id !== active) awaitingSelection.set(id, performance.now() + 5000);
            return true;
        } catch (error) {
            console.warn('Could not restore cached song', error);
            return false;
        }
    }

    function loadSong(id) {
        if (!loading.has(id)) loading.set(id, restore(id).finally(() => loading.delete(id)));
        return loading.get(id);
    }

    return {
        initialise, loadSong, selectSong, release,
        writing(path) {
            if (!path.startsWith('/data/typebeat/files/')) return;
            resident.add(path);
            stored.delete(path);
        },
        committed(path, data) {
            if (path === '/data/typebeat/client.realm') index(data);
            if (resident.has(path)) stored.add(path);
        },
        remove(path) {
            resident.delete(path);
            stored.delete(path);
        },
    };
}
