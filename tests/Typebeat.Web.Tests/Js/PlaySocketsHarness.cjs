const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/sockets.js');
    global.WebSocket = class { };
    await import('data:text/javascript;base64,' + fs.readFileSync(source).toString('base64'));

    // As the runtime's page side keeps the receives that wait for a message, and answers them all when a socket closes.
    const receives = Symbol.for('wasm ws_pending_receive_promise_queue');
    const handle = Symbol.for('wasm cs_owned_js_handle');
    class Queue {
        items = [];
        getLength() { return this.items.length; }
        enqueue(item) { this.items.push(item); }
        dequeue() { return this.items.shift(); }
        peek() { return this.items[0]; }
        drain(each) { while (this.getLength()) each(this.dequeue()); }
    }
    const receive = (name, isDone = false) => ({ name, isDone, reject(error) { this.isDone ||= !!error; } });
    const open = (...waiting) => {
        const socket = new WebSocket('wss://x');
        socket[receives] = new Queue();
        socket[handle] = 5;
        for (const item of waiting) socket[receives].enqueue(item);
        return socket;
    };
    const answered = socket => {
        const names = [];
        socket[receives].drain(item => names.push(item.name));
        return names;
    };

    // A receive that waits is answered.
    assert.deepEqual(answered(open(receive('waiting'))), ['waiting']);

    // One that .NET has cancelled is not, and the message is for the one after it.
    assert.deepEqual(answered(open(receive('cancelled', true))), []);
    const socket = open(receive('cancelled', true), receive('next'));
    assert.equal(socket[receives].getLength(), 1);
    assert.deepEqual(answered(socket), ['next']);

    // Nothing is written for a socket that .NET has let go of. What still waited on it ends.
    const last = receive('last');
    const gone = open(last);
    gone[handle] = undefined;
    assert.deepEqual(answered(gone), []);
    assert.equal(last.isDone, true);

    process.stdout.write(JSON.stringify({ ok: true }));
})().catch(error => {
    console.error(error);
    process.exit(1);
});
