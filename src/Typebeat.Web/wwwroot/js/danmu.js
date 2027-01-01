// Danmu on the classic player: the short comments players post during a play of a difficulty, shown at the song time
// they were written, flying right to left across the band between the health bar and the lyric stack. The list comes
// from GET /play/map/{set}/danmu (play.js), the same one the game reads; posting is the game's alone.
//
// Each danmu takes DANMU_CROSS_MS to cross: it enters with its left edge on the band's right edge and leaves when its
// right edge passes the band's left edge, so a longer one moves a little faster. It is placed on song time (the
// player's nowMs), so a skip or a pause moves it with the song. It flies in the highest lane that is free: the one
// before it in that lane has fully entered, and cannot be caught up before it leaves. A danmu with no free lane is
// not shown. The band holds as many lanes as fit; none fit, nothing flies.
//
// Loaded after typebeat-core.js and before typebeat-player.js (PlayEndpoints.RevisionScripts).

(function (Core) {
    'use strict';

    const DANMU_CROSS_MS = 8000;
    // A lane's height, in the danmu font's em.
    const DANMU_LANE_EM = 1.3;
    // The danmu font against the lyrics': the desktop's 24 px beside its 42 px lyrics.
    const DANMU_FONT_RATIO = 24 / 42;

    // The left edge of a danmu `width` wide that entered at `time`, at `now`, on a band `bandWidth` wide.
    function danmuLeftAt(time, width, bandWidth, now) {
        return bandWidth - (bandWidth + width) * (now - time) / DANMU_CROSS_MS;
    }

    // Whether `next` may follow `prev` in one lane: prev has fully entered by the time next enters, and next, moving at
    // its own speed, is still behind prev's tail when prev leaves (both move in straight lines, so the two ends suffice).
    function laneIsFree(prev, next, bandWidth) {
        const elapsed = next.time - prev.time;
        if (elapsed >= DANMU_CROSS_MS) return true;
        if ((bandWidth + prev.width) * elapsed < prev.width * DANMU_CROSS_MS) return false;
        const remaining = prev.time + DANMU_CROSS_MS - next.time;
        return (bandWidth + next.width) * remaining <= bandWidth * DANMU_CROSS_MS;
    }

    // Places a difficulty's danmu: [{ id, time, text, width, lane }] in time order, the ones with no free lane left
    // out. `measure(text)` answers a text's width on screen.
    function scheduleDanmu(list, bandWidth, laneCount, measure) {
        const placed = [];
        if (!(bandWidth > 0) || !(laneCount > 0)) return placed;

        const ordered = list.slice().sort((a, b) => (a.time - b.time) || (a.id - b.id));
        const lastInLane = new Array(laneCount).fill(null);

        for (const d of ordered) {
            const item = { id: d.id, time: d.time, text: d.text, width: measure(d.text), lane: -1 };
            for (let lane = 0; lane < laneCount; lane++) {
                if (!lastInLane[lane] || laneIsFree(lastInLane[lane], item, bandWidth)) {
                    item.lane = lane;
                    lastInLane[lane] = item;
                    break;
                }
            }
            if (item.lane >= 0) placed.push(item);
        }
        return placed;
    }

    // The placed danmu on screen at `now`: entered, and not yet gone.
    function visibleDanmuAt(placed, now) {
        // The first one that entered after now - DANMU_CROSS_MS.
        let low = 0, high = placed.length;
        while (low < high) {
            const mid = (low + high) >> 1;
            if (placed[mid].time <= now - DANMU_CROSS_MS) low = mid + 1;
            else high = mid;
        }
        const visible = [];
        for (let i = low; i < placed.length && placed[i].time <= now; i++) visible.push(placed[i]);
        return visible;
    }

    // The layer itself: a positioned box over the player, from the bottom of `above` (the health bar) to the top of
    // `below` (the lyric stack), inserted before `before` (the overlay, which covers it). `source` is the list or a
    // promise of it; until it arrives, and if it fails, nothing flies.
    function mountDanmuLayer(root, above, below, before, source) {
        const layer = document.createElement('div');
        layer.className = 'tb-danmu';
        layer.setAttribute('aria-hidden', 'true');
        root.insertBefore(layer, before);

        let list = null;
        let placed = [];
        let laneHeight = 0;
        let lastNow = null;
        const shown = new Map(); // id -> span on screen
        let context = null;

        Promise.resolve(source).then(
            (danmu) => { list = Array.isArray(danmu) ? danmu : []; layout(); },
            () => { list = []; });

        function measure(text) {
            const style = getComputedStyle(layer);
            if (!context) {
                const canvas = document.createElement('canvas');
                context = canvas.getContext ? canvas.getContext('2d') : null;
            }
            if (context) {
                context.font = `${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
                return context.measureText(text).width;
            }
            return text.length * (parseFloat(style.fontSize) || 16) * 0.6;
        }

        function clear() {
            for (const span of shown.values()) span.remove();
            shown.clear();
        }

        // Works the band out again from where the health bar and the stack are now, and places every danmu again.
        function layout() {
            clear();
            placed = [];
            if (!list || !list.length) return;

            const rootBox = root.getBoundingClientRect();
            const top = above.getBoundingClientRect().bottom - rootBox.top;
            const bottom = below.getBoundingClientRect().top - rootBox.top;
            layer.style.top = top.toFixed(1) + 'px';
            layer.style.height = Math.max(0, bottom - top).toFixed(1) + 'px';

            // The lyric size follows the window (site.css), so the danmu size is taken from it each time.
            const lyricSize = parseFloat(getComputedStyle(below).fontSize);
            if (lyricSize > 0) layer.style.fontSize = (lyricSize * DANMU_FONT_RATIO).toFixed(2) + 'px';

            laneHeight = (parseFloat(getComputedStyle(layer).fontSize) || 16) * DANMU_LANE_EM;
            const lanes = Math.floor(Math.max(0, bottom - top) / laneHeight);
            placed = scheduleDanmu(list, layer.clientWidth, lanes, measure);
            if (lastNow !== null) update(lastNow);
        }

        function update(now) {
            lastNow = now;
            const visible = visibleDanmuAt(placed, now);
            const keep = new Set();
            const bandWidth = layer.clientWidth;

            for (const d of visible) {
                keep.add(d.id);
                let span = shown.get(d.id);
                if (!span) {
                    span = document.createElement('span');
                    span.className = 'tb-danmu-item';
                    span.textContent = d.text;
                    layer.appendChild(span);
                    shown.set(d.id, span);
                }
                const x = danmuLeftAt(d.time, d.width, bandWidth, now);
                span.style.transform = `translate(${x.toFixed(1)}px, ${(d.lane * laneHeight).toFixed(1)}px)`;
            }

            for (const [id, span] of shown) {
                if (!keep.has(id)) { span.remove(); shown.delete(id); }
            }
        }

        // Nothing flies between plays.
        function hide() {
            clear();
            lastNow = null;
        }

        function destroy() {
            hide();
            layer.remove();
        }

        return { layout, update, hide, destroy, element: layer };
    }

    Core.danmu = {
        DANMU_CROSS_MS,
        DANMU_LANE_EM,
        DANMU_FONT_RATIO,
        danmuLeftAt,
        laneIsFree,
        scheduleDanmu,
        visibleDanmuAt,
        mountDanmuLayer
    };
})(window.TypeBeatCore);
