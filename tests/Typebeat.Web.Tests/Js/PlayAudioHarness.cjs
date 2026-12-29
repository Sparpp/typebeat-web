const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    // The page's sound, on a context that keeps which node leads where.
    const made = [];
    const node = kind => {
        const param = () => ({ value: 0 });
        const self = {
            kind, to: null, gain: param(), frequency: param(), Q: param(),
            connect(next) { self.to = next; },
            disconnect() { self.to = null; },
        };
        made.push(self);
        return self;
    };
    global.window = { addEventListener: () => { } };
    global.AudioContext = class {
        sampleRate = 48000;
        destination = node('destination');
        createGain() { return node('gain'); }
        createBiquadFilter() { return node('filter'); }
    };
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/audio.js');
    const text = fs.readFileSync(source, 'utf8').replace("import { getBytes } from './library.js';", '');
    const { createAudio } = await import('data:text/javascript;base64,' + Buffer.from(text).toString('base64'));

    const audio = createAudio({});
    const mixer = audio.createMixer();
    const [input, output] = made.slice(-2);
    const route = () => {
        const kinds = [];
        for (let at = input.to; at; at = at.to) {
            if (at === output) return kinds;
            kinds.push(at);
        }
        assert.fail('the mixer is not connected');
    };
    const filters = () => made.filter(n => n.kind === 'filter').length;
    const lowpass = frequency => [0, frequency, 1, 0], highpass = frequency => [1, frequency, 1, 0];

    // A sweep moves one filter. It does not put in a new one every frame.
    for (let i = 0; i < 60; i++) audio.setMixerEffects(mixer, lowpass(20000 - i * 300));
    const [sweep] = route();
    assert.equal(filters(), 1);
    assert.equal(route().length, 1);
    assert.equal(sweep.frequency.value, 20000 - 59 * 300);

    // Another filter comes in ahead of it and goes again. The first keeps its place in the sound all the time.
    audio.setMixerEffects(mixer, [...highpass(300), ...lowpass(500)]);
    assert.deepEqual(route().map(n => n.type), ['highpass', 'lowpass']);
    assert.equal(route()[1], sweep);
    assert.equal(sweep.frequency.value, 500);
    audio.setMixerEffects(mixer, lowpass(400));
    assert.deepEqual(route(), [sweep]);

    // Without filters the sound goes straight through.
    audio.setMixerEffects(mixer, []);
    assert.deepEqual(route(), []);
    assert.equal(sweep.to, null);

    process.stdout.write(JSON.stringify({ ok: true }));
})().catch(error => {
    console.error(error);
    process.exit(1);
});
