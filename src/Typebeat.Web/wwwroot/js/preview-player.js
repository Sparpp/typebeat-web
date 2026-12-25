// Site-wide beatmap preview player. Singleton <audio>: starting any preview stops the one
// already playing. Buttons are any .preview-btn with data-preview (the 30 s clip URL); the
// conic-gradient progress ring is driven by the --progress custom property on the button.
// Vanilla JS on purpose, no framework anywhere on this site.
(function () {
    'use strict';

    // Playback level for every preview on the site (0..1). Set to 0.1; the previews were
    // uncomfortably loud at the browser default of 1.0, so this is a 90% cut.
    var PREVIEW_VOLUME = 0.1;

    var audio = null;
    var current = null;
    var context = null; // only while a clip plays on a phone that does not let the page set its level

    // An iPhone leaves the level of an <audio> element to its buttons and plays every clip at full level. It takes the
    // value at first and puts it back to 1 a moment later, so an element of its own is set here, ahead of any click.
    var probe = new Audio();
    probe.volume = PREVIEW_VOLUME;

    function volumeLocked() {
        if (probe.volume === 1) return true;
        try { return probe.matches(':volume-locked'); } catch (e) { return false; }
    }

    // As typebeat-player.js does: without this an iPhone set to silent could mute what goes through Web Audio.
    function setAudioSession(type) {
        try { if (navigator.audioSession) navigator.audioSession.type = type; } catch (e) {}
    }

    // Web Audio can turn the clip down where the element cannot. Called inside the click, which is what lets the context start.
    function playThroughGain(clip) {
        var AC = window.AudioContext || window.webkitAudioContext;
        if (!AC) return;

        try {
            setAudioSession('playback');
            context = new AC();
            var gain = context.createGain();
            gain.gain.value = PREVIEW_VOLUME;
            gain.connect(context.destination);
            context.createMediaElementSource(clip).connect(gain);
            context.resume().catch(function () {});
        } catch (e) { console.error(e); }
    }

    function stop() {
        if (audio) {
            // Dropping the source this way, rather than assigning src = '', does not fire an
            // error event on the element being let go.
            audio.pause();
            audio.removeAttribute('src');
            audio.load();
            audio = null;
        }

        if (context) {
            context.close().catch(function () {});
            context = null;
            setAudioSession('auto');
        }

        if (current) {
            current.classList.remove('is-playing');
            current.style.removeProperty('--progress');
            current.setAttribute('aria-label', current.dataset.playLabel || 'Play preview');
            current = null;
        }
    }

    // Other scripts stop the preview through this, e.g. /play when it opens a map, so the clip
    // does not keep playing under the song (the picker that holds its button is hidden by then).
    window.TypebeatPreview = { stop: stop };

    document.addEventListener('click', function (e) {
        var btn = e.target.closest ? e.target.closest('.preview-btn') : null;
        if (!btn || !btn.dataset.preview)
            return;

        e.preventDefault();

        if (btn === current) {
            stop();
            return;
        }

        stop();

        var clip = new Audio(btn.dataset.preview);
        current = btn;
        audio = clip;
        if (volumeLocked())
            playThroughGain(clip);
        else
            audio.volume = PREVIEW_VOLUME;

        // Every handler is bound to its own element and button and does nothing once another
        // preview has replaced it, so a late event from an old clip never stops the new one.
        function stopIfCurrent() {
            if (audio === clip)
                stop();
        }

        clip.addEventListener('timeupdate', function () {
            if (audio === clip && isFinite(clip.duration) && clip.duration > 0)
                btn.style.setProperty('--progress', ((clip.currentTime / clip.duration) * 100).toFixed(1) + '%');
        });

        // The preview object is already a 30 s clip, so natural end == clip end.
        clip.addEventListener('ended', stopIfCurrent);
        clip.addEventListener('error', stopIfCurrent);
        // A media key, the browser's own control, unplugged headphones, or another app that takes the sound.
        clip.addEventListener('pause', stopIfCurrent);

        btn.classList.add('is-playing');
        // The card names its button by title; keep that name to restore when the preview stops.
        if (!btn.dataset.playLabel)
            btn.dataset.playLabel = btn.getAttribute('aria-label') || 'Play preview';
        btn.setAttribute('aria-label', 'Stop preview');
        clip.play().catch(stopIfCurrent);
    });
})();
