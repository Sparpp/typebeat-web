const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/gl.js');
    const { reloadWhenLost } = await import('data:text/javascript;base64,' + fs.readFileSync(source).toString('base64'));

    // One page of a tab: what the tab remembers stays the same over a reload.
    const memory = new Map();
    const storage = () => ({ getItem: key => memory.get(key) ?? null, setItem: (key, value) => memory.set(key, String(value)) });
    let time = 1800000000000;
    const open = (options = {}) => {
        const canvas = new EventTarget(), page = Object.assign(new EventTarget(), { visibilityState: 'visible' });
        const opened = { page, reloads: 0, lose: () => canvas.dispatchEvent(new Event('webglcontextlost')) };
        reloadWhenLost(canvas, { storage, now: () => time, page, reload: () => { opened.reloads++; }, ...options });
        return opened;
    };

    const first = open();
    assert.equal(first.reloads, 0);
    first.lose();
    assert.equal(first.reloads, 1);

    // Lost again at once: a driver that keeps failing does not keep the page loading.
    time += 20000;
    const second = open();
    second.lose();
    assert.equal(second.reloads, 0);

    // Much later it is worth another try.
    time += 180000;
    const third = open();
    third.lose();
    assert.equal(third.reloads, 1);

    // Behind another tab the page waits until somebody looks at it.
    time += 180000;
    const hidden = open();
    hidden.page.visibilityState = 'hidden';
    hidden.lose();
    assert.equal(hidden.reloads, 0);
    hidden.page.visibilityState = 'visible';
    hidden.page.dispatchEvent(new Event('visibilitychange'));
    hidden.page.dispatchEvent(new Event('visibilitychange'));
    assert.equal(hidden.reloads, 1);

    // Without a memory it cannot tell a second time from a first one, so it leaves the page alone.
    time += 180000;
    const forgetful = open({ storage: () => { throw new Error('denied'); } });
    forgetful.lose();
    assert.equal(forgetful.reloads, 0);

    process.stdout.write(JSON.stringify({ ok: true }));
})().catch(error => {
    console.error(error);
    process.exit(1);
});
