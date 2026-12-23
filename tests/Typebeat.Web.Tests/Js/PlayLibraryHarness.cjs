const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/library.js');
    const { createLibrary, fetchSongs } = await import('data:text/javascript;base64,' + fs.readFileSync(source).toString('base64'));

    const asked = [];
    let answer;
    globalThis.fetch = async (address, options) => {
        asked.push({ address, ...options });
        return answer(address, options);
    };
    const later = () => new Promise(resolve => setTimeout(resolve, 20));

    // The list comes in parts, is the same for every visitor, and is asked for again when the site had a bad moment.
    const sets = Array.from({ length: 120 }, (_, i) => ({ id: i + 1 }));
    let failures = 1;
    answer = () => failures-- > 0 ? new Response('', { status: 502 }) : Response.json({ sets });
    const parts = (await fetchSongs()).map(part => JSON.parse(part));
    assert.deepEqual(parts.map(part => part.length), [50, 50, 20]);
    assert.deepEqual(parts.flat(), sets);
    assert.deepEqual(asked.map(a => [a.address, a.credentials]), [['/play/library', 'omit'], ['/play/library', 'omit']]);

    // A site without songs still answers.
    answer = () => Response.json({ sets: [] });
    assert.deepEqual((await fetchSongs()).map(part => JSON.parse(part)), [[]]);

    // The game's side.
    const put = {}, arrived = [], received = [];
    const library = createLibrary({
        Put: (hash, data) => { put[hash] = Buffer.from(data).toString('utf8'); },
        Arrived: (hash, data, picture) => arrived.push([hash, data && Buffer.from(data).toString('utf8'), picture]),
        Receiving: (hash, size) => received.push([hash, size]),
    });

    // Charts are handed over by themselves. The rest of the answer goes to the game without them.
    asked.length = 0;
    answer = () => Response.json({
        id: 7,
        files: [
            { name: 'a.osu', file: 'aa.osu', size: 5, text: 'ひとつ' },
            { name: 'b.osu', file: 'bb.osu', size: 3, data: Buffer.from('two').toString('base64') },
            { name: 'song.mp3', file: 'cc.mp3', size: 9 },
        ],
    });
    assert.deepEqual(JSON.parse(await library.fetchDocument('/play/library/7', false, false)), {
        id: 7,
        files: [{ name: 'a.osu', file: 'aa.osu', size: 5 }, { name: 'b.osu', file: 'bb.osu', size: 3 }, { name: 'song.mp3', file: 'cc.mp3', size: 9 }],
    });
    assert.deepEqual(put, { aa: 'ひとつ', bb: 'two' });
    await library.fetchDocument('/play/library/7', true, true);
    assert.deepEqual(asked.map(a => [a.credentials, a.cache]), [['omit', 'default'], ['same-origin', 'reload']]);

    // One the visitor cannot have is asked for once.
    asked.length = 0;
    answer = () => new Response('', { status: 404 });
    assert.equal(await library.fetchDocument('/play/library/8', false, false), null);
    library.fetchFile('dd', '/play/library/8/dd.mp3', false, 0);
    await later();
    assert.equal(asked.length, 2);
    assert.deepEqual(arrived.splice(0), [['dd', null, false]]);

    // A file, and how much of it is in.
    answer = () => new Response('a song');
    library.fetchFile('cc', '/play/library/7/cc.mp3', false, 0);
    await later();
    assert.deepEqual(arrived.splice(0), [['cc', 'a song', false]]);
    assert.deepEqual(received.splice(0), [['cc', 6]]);

    // One nobody waits for any more is not handed over, also when it was asked for again since.
    const waiting = [];
    answer = (_, { signal }) => new Promise((resolve, reject) => {
        waiting.push(resolve);
        signal.addEventListener('abort', () => reject(signal.reason));
    });
    library.fetchFile('ee', '/play/library/7/ee.png', false, 0);
    library.cancelFile('ee');
    await later();
    assert.deepEqual(arrived, []);
    library.fetchFile('ee', '/play/library/7/ee.png', false, 0);
    waiting[1](new Response('second'));
    await later();
    assert.deepEqual(arrived, [['ee', 'second', false]]);

    console.log(JSON.stringify({ ok: true }));
})().catch(error => {
    console.error(error);
    process.exit(1);
});
