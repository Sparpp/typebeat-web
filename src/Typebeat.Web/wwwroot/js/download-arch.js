// download-arch.js: the macOS card's choice between the Apple Silicon and the Intel Mac build
// (backlog 555).
//
// Every Mac browser's User-Agent says "Intel Mac OS X", Apple Silicon ones included, so the server
// cannot tell the two apart. The card's links point at the Apple Silicon build and carry the Intel
// build's route in data-intel-href (Pages/Shared/_DownloadCard.cshtml); this moves them onto the
// Intel build when the browser shows the visitor is on an Intel Mac. Two signals, in order:
//   1. User-Agent Client Hints (Chrome, Edge, Brave, Opera): the "architecture" high-entropy value
//      says "arm" or "x86" outright.
//   2. WebGL (Safari, Firefox, and Chromium with hints turned off): the GPU. A renderer string
//      naming an Apple M chip is Apple Silicon; one naming Intel, AMD or NVIDIA graphics is an
//      Intel Mac. Safari hides the renderer behind a generic "Apple GPU" on every Mac, so there the
//      texture formats decide: Apple Silicon GPUs decode ASTC and ETC compressed textures and offer
//      WEBGL_compressed_texture_astc / _etc, which no Intel Mac's GPU does.
// Anything less certain keeps the Apple Silicon build. It is what every Mac got before the Intel
// build existed, it covers every Mac sold since late 2020, and a visitor with JavaScript off gets
// it too; on Apple Silicon even a wrong Intel pick would still run (under Rosetta), so the rules
// only answer "intel" on positive evidence of Intel. Nothing is sent anywhere: the verdict only
// rewrites the two links on this page.
//
// Vanilla JS on purpose, no framework anywhere on this site.
(function () {
    'use strict';

    // The verdict for one set of signals: 'intel', 'apple-silicon' or null (unsure, keep the
    // default). Pure, so the harness can drive it without a browser:
    //   arch      the client hint's architecture: 'arm', 'x86', or '' / undefined when unavailable
    //   webgl     whether a WebGL context could be made at all
    //   renderer  the WebGL renderer string (the unmasked one where the browser offers it)
    //   astc, etc whether WEBGL_compressed_texture_astc / WEBGL_compressed_texture_etc are offered
    function decide(s) {
        if (s.arch === 'x86') return 'intel';
        if (s.arch === 'arm') return 'apple-silicon';
        if (!s.webgl) return null;

        var renderer = String(s.renderer || '');

        // Firefox ("Apple M1, or similar") and Chromium's ANGLE string ("ANGLE (Apple, ANGLE Metal
        // Renderer: Apple M2 Pro, ...)") name the chip.
        if (/\bApple M\d/i.test(renderer)) return 'apple-silicon';
        if (/\b(Intel|AMD|Radeon|NVIDIA|GeForce)\b/i.test(renderer)) return 'intel';

        if (s.astc || s.etc) return 'apple-silicon';

        // Safari's masked renderer on a GPU with neither format: an Intel Mac.
        if (/^\s*Apple GPU\s*$/i.test(renderer)) return 'intel';

        return null;
    }

    // The WebGL half of the signals, from a throwaway context that is released straight away.
    function webglSignals() {
        var none = { webgl: false, renderer: '', astc: false, etc: false };
        var gl = null;

        try {
            var canvas = document.createElement('canvas');
            gl = canvas.getContext('webgl') || canvas.getContext('experimental-webgl') || canvas.getContext('webgl2');
        } catch (e) {
            gl = null;
        }

        if (!gl)
            return none;

        var renderer = '';

        try {
            renderer = String(gl.getParameter(gl.RENDERER) || '');

            // Chromium and Safari answer RENDERER with a placeholder ("WebKit WebGL") and keep the
            // real string behind the debug extension. Firefox answers RENDERER for real and warns
            // about the extension, so it is only asked when RENDERER said nothing useful.
            if (!renderer || /WebKit WebGL/i.test(renderer)) {
                var info = gl.getExtension('WEBGL_debug_renderer_info');
                if (info)
                    renderer = String(gl.getParameter(info.UNMASKED_RENDERER_WEBGL) || renderer);
            }
        } catch (e) {
            renderer = '';
        }

        var extensions = [];

        try {
            extensions = gl.getSupportedExtensions() || [];
        } catch (e) {
            extensions = [];
        }

        try {
            var lose = gl.getExtension('WEBGL_lose_context');
            if (lose)
                lose.loseContext();
        } catch (e) {
            // A context that will not be released is reclaimed with the canvas anyway.
        }

        return {
            webgl: true,
            renderer: renderer,
            astc: extensions.indexOf('WEBGL_compressed_texture_astc') >= 0,
            etc: extensions.indexOf('WEBGL_compressed_texture_etc') >= 0
        };
    }

    // A desktop Mac: every Mac browser reports the MacIntel platform, Apple Silicon included. An
    // iPad asking for the desktop site does too, but has touch points, and there is no iPad build.
    function onMac() {
        var uad = navigator.userAgentData;
        if (uad && uad.platform)
            return uad.platform === 'macOS';

        return navigator.platform === 'MacIntel' && !(navigator.maxTouchPoints > 1);
    }

    function useIntel(links) {
        for (var i = 0; i < links.length; i++)
            links[i].setAttribute('href', links[i].getAttribute('data-intel-href'));
    }

    window.TypeBeatMacArch = { decide: decide };

    if (typeof document === 'undefined')
        return;

    var links = document.querySelectorAll('a[data-intel-href]');

    if (links.length === 0 || !onMac())
        return;

    var uad = navigator.userAgentData;
    var hint = uad && typeof uad.getHighEntropyValues === 'function'
        ? uad.getHighEntropyValues(['architecture']).then(
            function (values) { return (values && values.architecture) || ''; },
            function () { return ''; })
        : Promise.resolve('');

    hint.then(function (arch) {
        var signals = arch === 'arm' || arch === 'x86' ? { arch: arch } : webglSignals();
        signals.arch = arch;

        if (decide(signals) === 'intel')
            useIntel(links);
    });
})();
