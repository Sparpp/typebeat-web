// Web Audio for the framework's tracks, samples and mixers (see Framework/Browser/WebAudio.cs).
import { getBytes } from './library.js';

export function createAudio(exports) {
    const context = new AudioContext({ latencyHint: 'interactive' });
    const master = context.createGain();
    master.connect(context.destination);

    const buffers = new Map();
    const loads = new Map(); // what is being fetched or decoded, by the id its buffer will have
    const mixers = new Map();
    const voices = new Map();
    let nextBuffer = 1, nextMixer = 1, nextVoice = 1;

    // BASS FX biquad kinds, in BQFType order.
    const filterTypes = ['lowpass', 'highpass', 'bandpass', 'bandpass', 'notch', 'allpass', 'peaking', 'lowshelf', 'highshelf'];

    function resume() {
        if (context.state !== 'running') context.resume().catch(() => {});
    }

    for (const event of ['pointerdown', 'keydown', 'touchend'])
        window.addEventListener(event, resume, { capture: true });

    // The context time of the sample being heard now, interpolated between render quanta.
    function now() {
        if (context.getOutputTimestamp) {
            const stamp = context.getOutputTimestamp();
            if (stamp.contextTime > 0 && stamp.performanceTime > 0)
                return stamp.contextTime + Math.max(0, performance.now() - stamp.performanceTime) / 1000;
        }
        return Math.max(0, context.currentTime - (context.outputLatency || context.baseLatency || 0));
    }

    function mixerInput(id) {
        return mixers.get(id)?.input ?? master;
    }

    // A buffer given up before it was ready is not kept, and the game does not hear of it again.
    function finish(id, buffer) {
        if (!loads.delete(id)) return;
        if (buffer) buffers.set(id, buffer);
        exports.Decoded(id, buffer ? buffer.duration : -1);
    }

    return {
        context,
        resume,
        now,

        // For diagnostics in the browser console.
        stats: () => ({
            state: context.state,
            time: context.currentTime,
            buffers: buffers.size,
            mixers: mixers.size,
            voices: voices.size,
            sources: [...voices.values()].filter(v => v.source).length,
        }),

        decode(view) {
            const id = nextBuffer++;
            const bytes = view.slice();
            loads.set(id, null);
            context.decodeAudioData(bytes.buffer).then(buffer => finish(id, buffer), () => finish(id, null));
            return id;
        },
        // A song of the site's, which plays as soon as it is in.
        decodeFrom(address, signedIn) {
            const id = nextBuffer++;
            const abort = new AbortController();
            loads.set(id, abort);
            getBytes(address, signedIn, abort.signal, size => {
                if (loads.has(id)) exports.Received(id, size);
            })
                .then(bytes => context.decodeAudioData(bytes.buffer))
                .then(buffer => finish(id, buffer), error => {
                    if (!abort.signal.aborted) console.warn(`Could not load a song: ${error.message}`);
                    finish(id, null);
                });
            return id;
        },
        release(id) {
            loads.get(id)?.abort();
            loads.delete(id);
            buffers.delete(id);
        },

        createMixer() {
            const id = nextMixer++;
            const input = context.createGain();
            const output = context.createGain();
            input.connect(output);
            output.connect(master);
            mixers.set(id, { input, output, filters: [] });
            return id;
        },
        setMixerEffects(id, values) {
            const mixer = mixers.get(id);
            if (!mixer) return;
            // A filter keeps its node while the game moves it, which it does every frame of a sweep: a new node starts from
            // silence, and the jump is heard as a click.
            const before = [...mixer.filters];
            const filters = [];
            for (let i = 0; i + 3 < values.length; i += 4) {
                const type = filterTypes[values[i]] ?? 'lowpass';
                const at = before.findIndex(filter => filter.type === type);
                const filter = at < 0 ? context.createBiquadFilter() : before.splice(at, 1)[0];
                filter.type = type;
                filter.frequency.value = Math.min(values[i + 1], context.sampleRate / 2 - 1);
                filter.Q.value = values[i + 2];
                filter.gain.value = values[i + 3];
                filters.push(filter);
            }
            if (filters.length === mixer.filters.length && filters.every((filter, i) => filter === mixer.filters[i])) return;
            mixer.input.disconnect();
            for (const filter of mixer.filters) filter.disconnect();
            mixer.filters = filters;
            let tail = mixer.input;
            for (const filter of filters) {
                tail.connect(filter);
                tail = filter;
            }
            tail.connect(mixer.output);
        },
        disposeMixer(id) {
            const mixer = mixers.get(id);
            if (!mixer) return;
            mixer.output.disconnect();
            mixers.delete(id);
        },

        // The scale is a map's own volume: applied to the song itself, with what passes full level cut off,
        // ahead of the player's volume (setVoice).
        createVoice(buffer, mixer, analyse, scale) {
            const id = nextVoice++;
            const gain = context.createGain();
            const pan = context.createStereoPanner();
            gain.connect(pan);
            let input = gain;
            if (scale !== 1) {
                input = context.createGain();
                input.gain.value = scale;
                const limit = context.createWaveShaper();
                limit.curve = new Float32Array([-1, 1]);
                input.connect(limit);
                limit.connect(gain);
            }
            let analyser = null;
            if (analyse) {
                analyser = context.createAnalyser();
                analyser.fftSize = 512;
                analyser.smoothingTimeConstant = 0;
                pan.connect(analyser);
            }
            pan.connect(mixerInput(mixer));
            voices.set(id, { buffer, input, gain, pan, analyser, source: null, rate: 1, mixer, time: null, frequency: null });
            return id;
        },
        playVoice(id, offset, rate, loop, loopStart) {
            const voice = voices.get(id);
            const buffer = voice && buffers.get(voice.buffer);
            if (!buffer) return now();
            if (voice.source) {
                try { voice.source.stop(); } catch { }
                voice.source.disconnect();
            }
            const source = context.createBufferSource();
            source.buffer = buffer;
            source.playbackRate.value = rate;
            source.loop = loop;
            if (loop) {
                source.loopStart = Math.min(loopStart, buffer.duration);
                source.loopEnd = buffer.duration;
            }
            source.connect(voice.input);
            source.onended = () => {
                source.disconnect();
                if (voice.source === source) voice.source = null;
            };
            source.start(0, Math.min(Math.max(0, offset), buffer.duration));
            voice.source = source;
            voice.rate = rate;
            // The source starts at the render clock's present, which is heard once now() reaches it.
            return context.currentTime;
        },
        stopVoice(id) {
            const voice = voices.get(id);
            if (!voice?.source) return;
            try { voice.source.stop(); } catch { }
            voice.source.disconnect();
            voice.source = null;
        },
        setVoice(id, volume, balance, rate) {
            const voice = voices.get(id);
            if (!voice) return;
            voice.gain.gain.value = volume;
            voice.pan.pan.value = Math.max(-1, Math.min(1, balance));
            if (voice.source && voice.rate !== rate) voice.source.playbackRate.value = rate;
            voice.rate = rate;
        },
        setVoiceMixer(id, mixer) {
            const voice = voices.get(id);
            if (!voice || voice.mixer === mixer) return;
            voice.pan.disconnect();
            if (voice.analyser) voice.pan.connect(voice.analyser);
            voice.pan.connect(mixerInput(mixer));
            voice.mixer = mixer;
        },
        disposeVoice(id) {
            const voice = voices.get(id);
            if (!voice) return;
            if (voice.source) {
                try { voice.source.stop(); } catch { }
                voice.source.disconnect();
            }
            voice.pan.disconnect();
            voices.delete(id);
        },
        amplitudes(id, view) {
            const voice = voices.get(id);
            if (!voice?.analyser) return;
            const isFloat = view instanceof Float64Array || view instanceof Float32Array;
            const floats = isFloat ? view.length : (view.length >>> 2);
            const out = isFloat ? view : (voice.out?.length === floats ? voice.out : (voice.out = new Float32Array(floats), voice.outBytes = new Uint8Array(voice.out.buffer), voice.out));
            const analyser = voice.analyser;
            const time = voice.time ??= new Float32Array(analyser.fftSize);
            const freq = voice.frequency ??= new Float32Array(analyser.frequencyBinCount);
            analyser.getFloatTimeDomainData(time);
            analyser.getFloatFrequencyData(freq);
            let peak = 0;
            for (let i = 0; i < time.length; i++) {
                const s = time[i];
                const a = s < 0 ? -s : s;
                if (a > peak) peak = a;
            }
            out[0] = out[1] = peak > 1 ? 1 : peak;
            const count = Math.min(freq.length, floats - 2);
            // ln(10) / 20 ~= 0.11512925464970229
            for (let i = 0; i < count; i++) {
                const db = freq[i];
                if (db <= -160 || !Number.isFinite(db)) out[i + 2] = 0;
                else {
                    const amp = Math.exp(db * 0.11512925464970229);
                    out[i + 2] = amp > 1 ? 1 : amp;
                }
            }
            if (!isFloat) view.set(voice.outBytes);
        },
    };
}
