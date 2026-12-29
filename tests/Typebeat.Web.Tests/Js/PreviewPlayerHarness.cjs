// Drives the served wwwroot/js/preview-player.js with a stand-in page and prints how loud a clip is played: in a browser that
// keeps the level it is given, on an iPhone (which puts it back to 1 a moment later, or says that it is locked), and where
// there is no Web Audio to turn the clip down with. Also what a button shows when its clip is paused by something else.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

function page(phone, webAudio = true) {
    const elements = [], contexts = [], listeners = [], session = { type: 'auto' };
    class Audio {
        constructor(src) { this.src = src; this.volume = 1; this.playing = false; this.level = null; this.heard = {}; elements.push(this); }
        matches() { if (phone !== 'locked') throw new Error('unknown selector'); return true; }
        addEventListener(type, listener) { this.heard[type] = listener; }
        removeAttribute() { this.src = ''; }
        load() {}
        pause() { this.playing = false; }
        play() { this.playing = true; return Promise.resolve(); }
    }
    class AudioContext {
        constructor() { this.open = true; this.session = session.type; this.destination = 'speakers'; contexts.push(this); }
        createGain() { const gain = { gain: { value: 1 }, connect(to) { gain.to = to; } }; return gain; }
        createMediaElementSource(clip) { return { connect(gain) { clip.through = { gain, context: this.context }; }, context: this }; }
        resume() { this.running = true; return Promise.resolve(); }
        close() { this.open = false; return Promise.resolve(); }
    }
    const window = webAudio ? { AudioContext } : {};
    const document = { addEventListener(type, listener) { listeners.push(listener); } };
    vm.runInNewContext(fs.readFileSync(path.join(path.dirname(process.argv[2]), 'preview-player.js'), 'utf8'),
        { window, document, Audio, navigator: { audioSession: session }, console: { error() {} }, isFinite });
    if (phone === 'reverts') for (const element of elements) element.volume = 1; // a moment after the page has loaded

    const button = () => {
        const classes = new Set();
        const b = { dataset: { preview: '/previews/1.mp3' }, classList: { add: c => classes.add(c), remove: c => classes.delete(c) },
            style: { removeProperty() {} }, label: 'Play preview of a song', getAttribute: () => b.label, setAttribute(_, label) { b.label = label; },
            closest: () => b, looks: () => (classes.has('is-playing') ? 'playing' : 'idle') + ', ' + b.label };
        return b;
    };
    return {
        button, elements,
        click(b) { for (const listener of listeners) listener({ target: b, preventDefault() {} }); },
        stop: () => window.TypebeatPreview.stop(),
        state() {
            const clip = elements[elements.length - 1];
            const heard = clip.through && clip.through.gain.to === 'speakers' && clip.through.context.running
                ? clip.through.gain.gain.value : 1;
            return {
                playing: clip.playing,
                level: (phone ? 1 : clip.volume) * heard,
                contexts: contexts.length,
                open: contexts.filter(c => c.open).length,
                session: contexts.length ? contexts[contexts.length - 1].session : null,
                sessionNow: session.type
            };
        }
    };
}

function play(phone, webAudio) {
    const p = page(phone, webAudio);
    const first = p.button();
    p.click(first);
    const started = p.state();
    p.click(p.button());
    const another = p.state();
    p.stop();
    return { started, another, stopped: p.state() };
}

function pausedFromOutside() {
    const p = page(null), first = p.button(), second = p.button();
    p.click(first);
    p.elements[1].playing = false;
    p.elements[1].heard.pause?.();
    const paused = first.looks();
    p.click(first);
    const again = { looks: first.looks(), playing: p.state().playing };

    // The page's own pause is told late as well, when the next clip is playing already.
    p.click(second);
    p.elements[2].heard.pause?.();
    return { paused, again, next: { looks: second.looks(), playing: p.state().playing } };
}

process.stdout.write(JSON.stringify({
    pausedFromOutside: pausedFromOutside(),
    computer: play(null),
    iphone: play('reverts'),
    iphoneLocked: play('locked'),
    iphoneWithoutWebAudio: play('reverts', false)
}));
