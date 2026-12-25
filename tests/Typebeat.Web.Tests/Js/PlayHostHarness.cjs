const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/host.js');
    const { createHost } = await importHost('Win32');
    const mac = await importHost('MacIntel');

    // The module looks at the player's system once, so each system gets its own copy.
    function importHost(platform) {
        Object.defineProperty(globalThis, 'navigator', { value: { platform }, configurable: true });
        return import(`data:text/javascript;base64,${fs.readFileSync(source).toString('base64')}#${platform}`);
    }

    // A page with nothing on it but the game, and what the game hears from it.
    class Node extends EventTarget {
        style = {}; attributes = {}; type = ''; value = ''; hidden = true; width = 800; height = 600;
        setAttribute(name, value) { this.attributes[name] = value; }
        getBoundingClientRect() { return { left: 0, top: 0, width: 800, height: 600 }; }
        focus() { document.activeElement = this; }
        blur() { if (document.activeElement === this) document.activeElement = null; }
        append() { }
    }
    const open = (create = createHost, layoutMap) => {
        const heard = [];
        const window = new EventTarget();
        const document = Object.assign(new EventTarget(), {
            body: new Node(), activeElement: null, created: [],
            createElement() { const node = new Node(); this.created.push(node); return node; },
            querySelector: () => null,
            getElementById: () => new Node(), // the loading screen, gone
        });
        Object.assign(globalThis, { window, document });
        Object.defineProperty(globalThis, 'navigator', {
            value: { keyboard: layoutMap && { getLayoutMap: async () => new Map(Object.entries(layoutMap)) } }, configurable: true,
        });
        const canvas = new Node();
        const win = new Proxy({}, { get: (_, name) => (...args) => { if (!['CapsLock', 'MouseMoveTo'].includes(name)) heard.push([name, ...args]); } });
        const host = create(canvas, { window: win, clipboard: {}, files: {} });
        const [field] = document.created;
        const send = (target, type, detail) => {
            const event = Object.assign(new Event(type, { cancelable: true }), detail);
            target.dispatchEvent(event);
            return event;
        };
        const key = (code, key, { type = 'keydown', states = [], ...detail } = {}) =>
            send(window, type, { code, key, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, isComposing: false, getModifierState: name => states.includes(name), ...detail });
        const take = () => heard.splice(0);
        return { host, canvas, field, send, key, take };
    };
    const A = 83, Q = 99, W = 105, Y = 107, Z = 108;

    // The game takes a keyboard for a US one, so one that is hears nothing more.
    let page = open();
    page.key('KeyA', 'a');
    page.key('KeyA', 'a', { type: 'keyup' });
    assert.deepEqual(page.take(), [['KeyEvent', A, true], ['KeyEvent', A, false]]);

    // One key of a French keyboard tells where its other moved letters are. It is told before the key itself, and once.
    page.key('KeyQ', 'A', { shiftKey: true });
    page.key('KeyA', 'q');
    assert.deepEqual(page.take(), [['Keymap', [Q, A, W, Z], ['a', 'q', 'z', 'w']], ['KeyEvent', Q, true], ['KeyEvent', A, true]]);

    // What a key types together with Alt or AltGr is not its own letter.
    page = open();
    page.key('KeyY', 'z', { altKey: true });
    page.key('KeyY', 'z', { states: ['AltGraph'] });
    assert.deepEqual(page.take(), [['KeyEvent', Y, true], ['KeyEvent', Y, true]]);

    // A browser that knows the keyboard tells it at once.
    page = open(createHost, { KeyA: 'a', KeyY: 'z', KeyZ: 'y', Semicolon: 'ö' });
    await new Promise(setImmediate);
    assert.deepEqual(page.take(), [['Keymap', [Y, Z, 124], ['z', 'y', 'ö']]]);

    // Shortcuts go by the letter: the browser gets the one for copying, wherever that key is, and the game the one for all.
    assert.equal(page.key('KeyC', 'c', { ctrlKey: true }).defaultPrevented, false);
    assert.equal(page.key('KeyI', 'c', { ctrlKey: true }).defaultPrevented, false);
    assert.equal(page.key('KeyQ', 'a', { ctrlKey: true }).defaultPrevented, true);
    assert.equal(page.key('Insert', 'Insert', { shiftKey: true }).defaultPrevented, false); // the other way to paste
    assert.equal(page.key('Insert', 'Insert').defaultPrevented, true);
    assert.equal(page.key('KeyC', 'с', { ctrlKey: true }).defaultPrevented, false); // a Russian keyboard's key for copying

    // A Mac says nothing of a key let go while Command is down.
    page = open(mac.createHost);
    page.key('MetaLeft', 'Meta', { metaKey: true });
    page.key('KeyA', 'a', { metaKey: true });
    page.key('ShiftLeft', 'Shift', { metaKey: true });
    assert.deepEqual(page.take(), [['KeyEvent', 7, true], ['KeyEvent', A, true], ['KeyEvent', A, false], ['KeyEvent', 1, true]]);
    // Its shortcuts of a play are the game's, not the browser's.
    for (const [code, key] of [['KeyA', 'a'], ['Backspace', 'Backspace']])
        assert.equal(page.key(code, key, { metaKey: true }).defaultPrevented, true);

    // In full screen the game gets Escape, where the browser hands it over. One that refuses, or cannot, changes nothing.
    page = open();
    const asked = [];
    const fullScreen = (keyboard, on) => {
        Object.defineProperty(globalThis, 'navigator', { value: { keyboard }, configurable: true });
        document.fullscreenElement = on ? new Node() : null;
        document.dispatchEvent(new Event('fullscreenchange'));
        return page.take();
    };
    const keyboard = { lock: async keys => { asked.push(keys); }, unlock: () => { asked.push('unlock'); } };
    assert.deepEqual([...fullScreen(keyboard, true), ...fullScreen(keyboard, false)], [['FullscreenChanged', true], ['FullscreenChanged', false]]);
    assert.deepEqual(asked, [['Escape'], 'unlock']);
    fullScreen({ lock: async () => { throw new Error('refused'); }, unlock() { } }, true);
    assert.deepEqual(fullScreen(undefined, false), [['FullscreenChanged', false]]);
    assert.deepEqual(fullScreen(undefined, true), [['FullscreenChanged', true]]);

    // Several mouse buttons at once: those between the first and the last come with a move. The browser hears that each was
    // used, or it would go a page back as well with the mouse's back button.
    page = open();
    const mouse = (type, buttons) => page.send(page.canvas, type, { pointerType: 'mouse', clientX: 0, clientY: 0, buttons }).defaultPrevented;
    assert.deepEqual([mouse('pointerdown', 1), mouse('pointermove', 9), mouse('pointermove', 9), mouse('pointermove', 8), mouse('pointerup', 0)], [true, true, false, true, true]);
    assert.deepEqual(page.take(), [['Button', 0, true], ['Button', 3, true], ['Button', 0, false], ['Button', 3, false]]);

    // In a play the keys count as they are. An input method that takes one is switched off, and the letter is not lost.
    page.host.imports.startTextInput(false, false);
    assert.equal(page.field.type, 'text');
    page.key('KeyG', 'Process');
    page.send(page.field, 'compositionstart', { data: '' });
    page.send(page.field, 'compositionupdate', { data: 'ㅎ' });
    page.send(page.field, 'compositionend', { data: 'ㅎ' });
    assert.deepEqual(page.take().slice(1), [['Text', 'g']]);
    assert.equal(page.field.type, 'password');
    page.send(page.field, 'input', { data: 'h', inputType: 'insertText', isComposing: false });
    assert.deepEqual(page.take(), [['Text', 'h']]);

    // It is there again for a search.
    page.host.imports.startTextInput(true, false);
    assert.equal(page.field.type, 'text');
    page.send(page.field, 'compositionstart', { data: '' });
    page.send(page.field, 'compositionupdate', { data: 'ㅎ' });
    page.send(page.field, 'compositionend', { data: '하' });
    assert.deepEqual(page.take(), [['Composition', 'ㅎ', 1, 0], ['Composition', '', 0, 0], ['Text', '하']]);

    // An accent that waits for its letter is no input method, whichever sign stands for it: é, and ň and ê, whose signs
    // Unicode counts as letters.
    for (const [code, sign, letter] of [['KeyE', '\u00B4', '\u00E9'], ['Equal', '\u02C7', '\u0148'], ['KeyI', '\u02C6', '\u00EA']]) {
        page = open();
        page.host.imports.startTextInput(false, false);
        page.key(code, 'Dead');
        page.send(page.field, 'compositionstart', { data: '' });
        page.send(page.field, 'compositionupdate', { data: sign });
        page.send(page.field, 'compositionupdate', { data: letter });
        page.send(page.field, 'compositionend', { data: letter });
        assert.equal(page.field.type, 'text');
        assert.deepEqual(page.take().filter(([name]) => name === 'Text'), [['Text', letter]]);
    }

    process.stdout.write(JSON.stringify({ ok: true }));
})().catch(error => {
    console.error(error);
    process.exit(1);
});
