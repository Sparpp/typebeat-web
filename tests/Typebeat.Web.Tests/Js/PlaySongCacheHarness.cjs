const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/song-cache.js');
    const { songCache } = await import('data:text/javascript;base64,' + fs.readFileSync(source).toString('base64'));

    // Existing on-disk format. Two sets share audio. The fourth file belongs
    // to a skin too, and the last is referenced by an unpublished local map.
    const files = [1, 2, 3, 4, 5].map(n => ({ $id: n, Hash: String(n).repeat(64) }));
    const paths = files.map(({ Hash }) => `/data/typebeat/files/${Hash[0]}/${Hash.slice(0, 2)}/${Hash}`);
    const [audio, first, second, skin, local] = paths;
    const refs = (...ids) => ids.map(File => ({ File }));
    const snapshot = Buffer.from(JSON.stringify({ format: 1, tables: [
        { type: 'typebeat.Game.Models.RealmFile', items: files },
        { type: 'typebeat.Game.Beatmaps.BeatmapSetInfo', items: [
            { ID: 'a', OnlineID: 1, Files: refs(1, 2, 4, 5) },
            { ID: 'b', OnlineID: 2, Files: refs(1, 3) },
            { ID: 'local', OnlineID: -1, Files: refs(5) },
        ] },
        { type: 'typebeat.Game.Skinning.SkinInfo', items: [{ Files: refs(4) }] },
    ] }));

    const cold = new Set(), memory = new Set(), reads = [];
    const host = {
        SetDeferred(id, value) { if (value) cold.add(id); else cold.delete(id); },
        Restore(key) { memory.add(key); },
        Release(key) { return memory.delete(key); },
    };
    const cache = songCache(async keys => {
        reads.push(...keys);
        return keys.map(() => new Uint8Array(1));
    });
    const skip = cache.initialise(host, snapshot, paths);
    assert.deepEqual(paths.filter(k => !skip.has(k)), [skin, local]);
    assert.deepEqual(cold, new Set(['a', 'b']));
    assert.deepEqual(reads, []);

    await Promise.all([cache.loadSong('a'), cache.loadSong('a')]);
    cache.selectSong('a');
    assert.deepEqual(reads, [audio, first]);
    await cache.loadSong('b');
    cache.selectSong('b');
    cache.release();
    assert.deepEqual(cold, new Set(['a']));
    assert.deepEqual(memory, new Set([audio, second]));
    assert.deepEqual(reads, [audio, first, second]);

    // Never evict the only copy of a pending or failed write.
    cache.writing(second);
    await cache.loadSong('a');
    cache.selectSong('a');
    cache.release();
    assert(memory.has(second));
    cache.committed(second, new Uint8Array(1));
    cache.release();
    assert.deepEqual(memory, new Set([audio, first]));
    assert.deepEqual(reads, [audio, first, second, first]);

    const incomplete = songCache(async () => [new Uint8Array(1), undefined]);
    memory.clear();
    incomplete.initialise(host, snapshot, [audio]);
    assert.equal(await incomplete.loadSong('a'), false);
    assert(cold.has('a'));
    assert.equal(memory.size, 0);
    console.log(JSON.stringify({ ok: true }));
})().catch(error => { console.error(error); process.exitCode = 1; });
