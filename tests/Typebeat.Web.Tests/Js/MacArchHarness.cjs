// Node harness for the macOS card's Apple Silicon or Intel choice (download-arch.js, backlog 555).
// The script publishes window.TypeBeatMacArch before it wires the document, so with no document
// defined it stops there and the harness drives the published decide() with the signals each
// browser actually reports on each kind of Mac. Emits { name: verdict } as JSON for
// MacArchScriptTest.
//
// Usage: node MacArchHarness.cjs <absolute path to typebeat-core.js>

'use strict';

const nodePath = require('path');

const corePath = process.argv[2];
if (!corePath) {
    process.stderr.write('missing typebeat-core.js path\n');
    process.exit(2);
}

global.window = {};
require(nodePath.join(nodePath.dirname(corePath), 'download-arch.js'));

const decide = global.window.TypeBeatMacArch.decide;

function gl(renderer, astc, etc) {
    return { arch: '', webgl: true, renderer: renderer, astc: !!astc, etc: !!etc };
}

const cases = {
    // Chromium answers the architecture client hint outright, whatever WebGL would say.
    chromeAppleSilicon: { arch: 'arm' },
    chromeIntel: { arch: 'x86' },
    chromeHintWinsOverWebgl: Object.assign(gl('Apple GPU', true, true), { arch: 'x86' }),

    // Safari masks the renderer on every Mac; the texture formats decide.
    safariAppleSilicon: gl('Apple GPU', true, true),
    safariAppleSiliconEtcOnly: gl('Apple GPU', false, true),
    safariIntel: gl('Apple GPU', false, false),

    // Firefox names the GPU in RENDERER.
    firefoxAppleSilicon: gl('Apple M1, or similar', false, false),
    firefoxIntel: gl('Intel(R) Iris(TM) Plus Graphics 655, or similar', false, false),
    firefoxIntelRadeon: gl('AMD Radeon Pro 5500M, or similar', false, false),

    // Chromium with client hints off still names the chip in ANGLE's unmasked string.
    angleAppleSilicon: gl('ANGLE (Apple, ANGLE Metal Renderer: Apple M2 Pro, Unspecified Version)', true, true),
    angleIntel: gl('ANGLE (Intel Inc., Intel(R) UHD Graphics 630, OpenGL 4.1)', false, false),
    angleNvidia: gl('ANGLE (NVIDIA Corporation, NVIDIA GeForce GT 750M OpenGL Engine, OpenGL 4.1)', false, false),

    // Unsure: keep the Apple Silicon default.
    noWebgl: { arch: '', webgl: false, renderer: '', astc: false, etc: false },
    resistFingerprinting: gl('Mozilla', false, false),
    emptyRenderer: gl('', false, false)
};

const out = {};
for (const name of Object.keys(cases))
    out[name] = decide(cases[name]);

process.stdout.write(JSON.stringify(out));
