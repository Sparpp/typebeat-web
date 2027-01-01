// Node harness for the classic player's danmu layer (wwwroot/js/danmu.js): where a danmu is at a given song time,
// which lane it takes, which are left out, which are on screen, and the layer driven over a small stand-in for the
// page. Emits its observations as JSON for DanmuScriptTest.
//
// Usage: node DanmuHarness.cjs <absolute path to typebeat-core.js>

'use strict';

const nodePath = require('path');

const corePath = process.argv[2];
if (!corePath) {
    process.stderr.write('missing typebeat-core.js path\n');
    process.exit(2);
}

global.window = {};
require(corePath);
require(nodePath.join(nodePath.dirname(corePath), 'danmu.js'));

const D = global.window.TypeBeatCore.danmu;
const out = {};

// Ten pixels a character.
const measure = (text) => text.length * 10;
const item = (id, time, text) => ({ id: id, time: time, text: text, own: false });

out.crossMs = D.DANMU_CROSS_MS;
out.leftAt = [0, 4000, 8000].map((now) => D.danmuLeftAt(0, 100, 1000, now));

out.laneFree = {
    notYetIn: D.laneIsFree({ time: 0, width: 100 }, { time: 500, width: 100 }, 1000),
    inAndSlower: D.laneIsFree({ time: 0, width: 100 }, { time: 800, width: 100 }, 1000),
    inButCatchesUp: D.laneIsFree({ time: 0, width: 100 }, { time: 800, width: 300 }, 1000),
    gone: D.laneIsFree({ time: 0, width: 900 }, { time: 8000, width: 900 }, 1000),
};

const list = [
    item(5, 1000, 'eeeeeeeeee'),
    item(1, 0, 'aaaaaaaaaa'),
    item(2, 100, 'bbbbbbbbbb'),
    item(3, 200, 'cccccccccc'),
    item(4, 300, 'dddddddddd'),
];
const placed = D.scheduleDanmu(list, 1000, 3, measure);
out.placed = placed.map((d) => `${d.id}:${d.lane}:${d.width}`);
out.noLanes = D.scheduleDanmu(list, 1000, 0, measure).length;
out.noWidth = D.scheduleDanmu(list, 0, 3, measure).length;
out.visibleAt = {
    before: D.visibleDanmuAt(placed, -1).map((d) => d.id),
    start: D.visibleDanmuAt(placed, 0).map((d) => d.id),
    middle: D.visibleDanmuAt(placed, 1000).map((d) => d.id),
    late: D.visibleDanmuAt(placed, 8050).map((d) => d.id),
    end: D.visibleDanmuAt(placed, 9000).map((d) => d.id),
};

// ---- the layer, over a stand-in page ------------------------------------------------------------

function element(tag) {
    return {
        tagName: tag,
        className: '',
        style: {},
        children: [],
        parent: null,
        attributes: {},
        textContent: '',
        clientWidth: 0,
        box: { top: 0, bottom: 0 },
        fontSize: '16px',
        setAttribute(name, value) { this.attributes[name] = value; },
        appendChild(child) { child.parent = this; this.children.push(child); return child; },
        insertBefore(child, before) {
            child.parent = this;
            const at = this.children.indexOf(before);
            this.children.splice(at < 0 ? this.children.length : at, 0, child);
            return child;
        },
        remove() {
            if (!this.parent) return;
            this.parent.children.splice(this.parent.children.indexOf(this), 1);
            this.parent = null;
        },
        getBoundingClientRect() { return this.box; },
        set innerHTML(v) { throw new Error('danmu text must never be markup'); },
    };
}

global.document = {
    createElement(tag) {
        const e = element(tag);
        // No canvas here: the layer falls back to an estimate of 0.6em a character.
        return e;
    },
};
global.getComputedStyle = (e) => ({ fontSize: e.style.fontSize || e.fontSize, fontWeight: '400', fontFamily: 'monospace' });

const root = element('div');
root.box = { top: 100, bottom: 700 };
const health = element('div');
health.box = { top: 150, bottom: 154 };
const stack = element('div');
stack.box = { top: 300, bottom: 500 };
stack.fontSize = '42px';
const overlay = element('div');
root.appendChild(health);
root.appendChild(stack);
root.appendChild(overlay);

const layer = D.mountDanmuLayer(root, health, stack, overlay, Promise.resolve([
    item(11, 1000, '<b>hi</b>'),
    item(12, 1000, 'second'),
    item(13, 1000, 'third'),
    item(14, 1000, 'fourth'),
]));

const spans = () => layer.element.children.map((s) => `${s.textContent}|${s.style.transform}`);

setImmediate(() => {
    layer.element.clientWidth = 1000;
    layer.layout();

    out.layer = {
        order: root.children.indexOf(layer.element) === root.children.indexOf(overlay) - 1,
        hidden: layer.element.attributes['aria-hidden'],
        top: layer.element.style.top,
        height: layer.element.style.height,
        fontSize: layer.element.style.fontSize,
    };

    layer.update(999);
    out.layer.beforeEntry = spans();
    layer.update(1000);
    out.layer.entered = spans();
    layer.update(5000);
    out.layer.halfway = spans();
    layer.update(9001);
    out.layer.gone = spans();
    layer.update(2000);
    layer.hide();
    out.layer.hiddenAfterPlay = spans();
    layer.destroy();
    out.layer.destroyed = root.children.indexOf(layer.element);

    process.stdout.write(JSON.stringify(out));
});
