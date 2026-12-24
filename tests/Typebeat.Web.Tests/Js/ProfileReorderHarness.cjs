// Drives the served wwwroot/js/profile-reorder.js with a stand-in page of three sections (a, b, c) and a server
// that answers when told to, and prints per case the orders it was sent and the order left on the page.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');
const source = fs.readFileSync(path.join(path.dirname(process.argv[2]), 'profile-reorder.js'), 'utf8');

function open() {
    const sent = [], answers = [], inPage = {}, inContainer = {};
    const on = listeners => ({ addEventListener: (type, listener) => (listeners[type] ??= []).push(listener) });
    const sections = ['a', 'b', 'c'].map((id, i) => ({
        dataset: { sectionId: id }, draggable: false, offsetParent: {}, offsetHeight: 10,
        classList: { add() { }, remove() { } },
        closest() { return this; },
        getBoundingClientRect() { return { top: 10 * list.indexOf(this), height: 10 }; },
        get nextSibling() { return list[list.indexOf(this) + 1] ?? null; },
    }));
    const list = [...sections];
    const container = {
        ...on(inContainer), classList: { add() { } },
        querySelectorAll: () => list,
        querySelector: selector => list.find(s => selector.includes('"' + s.dataset.sectionId + '"')),
        insertBefore(section, before) {
            list.splice(list.indexOf(section), 1);
            list.splice(before ? list.indexOf(before) : list.length, 0, section);
        },
        appendChild(section) { this.insertBefore(section, null); },
    };
    const status = { textContent: '', classList: { toggle() { }, add() { }, remove() { } } };
    const document = {
        ...on(inPage),
        querySelector: selector => selector === '[data-profile-sections]' ? container : selector === '.js-reorder-form' ? { action: '/order' } : status,
    };
    vm.runInNewContext(source, {
        document, window: { location: {}, setTimeout: callback => callback() }, console: { error() { } },
        FormData: class { ids = ''; append(_, id) { this.ids += id; } },
        fetch: (_, { body }) => { sent.push(body.ids); return new Promise(answer => answers.push(ok => answer({ ok, redirected: false }))); },
    });
    const fire = (listeners, type, event) => (listeners[type] ?? []).forEach(listener => listener(event));
    fire(inPage, 'DOMContentLoaded');

    const settle = () => new Promise(resolve => setImmediate(resolve));
    const order = () => list.map(s => s.dataset.sectionId).join('');
    return {
        move(id, way) {
            const section = sections.find(s => s.dataset.sectionId === id);
            const button = { dataset: { reorderMove: way }, focus() { }, closest: selector => selector === '[data-reorder-move]' ? button : section };
            fire(inContainer, 'click', { target: button });
        },
        // Fires an event as the browser does, on the section first and then on the page, and tells whether it was taken.
        drag(type, section, clientY) {
            const event = { target: section, clientY, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, dataTransfer: { setData() { } } };
            if (section) fire(inContainer, type, event);
            fire(inPage, type, event);
            return event.defaultPrevented;
        },
        sections,
        async answer(ok) { await settle(); answers.shift()(ok); await settle(); },
        result: async () => (await settle(), { sent: sent.join(' '), left: order() }),
    };
}

const cases = {
    async moved(page) { page.move('b', 'up'); await page.answer(true); },
    async backBeforeTheAnswer(page) { page.move('b', 'up'); page.move('b', 'down'); await page.answer(true); await page.answer(true); },
    async refused(page) { page.move('b', 'up'); await page.answer(false); },
    async refusedThenAgain(page) { page.move('b', 'up'); await page.answer(false); page.move('b', 'up'); await page.answer(true); },
    async refusedWithANewerOneWaiting(page) { page.move('b', 'up'); page.move('a', 'down'); await page.answer(false); await page.answer(true); },
    async bothRefused(page) { page.move('b', 'up'); page.move('a', 'down'); await page.answer(false); await page.answer(false); },
    async dropped(page) { carryB(page); page.drag('drop', page.sections[0]); page.drag('dragend', page.sections[1]); await page.answer(true); },
    // A release is only a drop where the last dragenter or dragover was taken; anywhere else the browser cancels.
    async droppedBesideTheColumn(page) {
        carryB(page);
        if (page.drag('dragover', null, 0)) page.drag('drop', null);
        page.drag('dragend', page.sections[1]);
        await page.answer(true);
    },
    // The section moved under the pointer, and the button is let go before the next dragover.
    async droppedRightAfterAMove(page) {
        carryB(page);
        if (page.drag('dragenter', page.sections[1], 0)) page.drag('drop', page.sections[1]);
        page.drag('dragend', page.sections[1]);
        await page.answer(true);
    },
    async escaped(page) { carryB(page); page.drag('dragend', page.sections[1]); },
    async escapedAfterAMove(page) { page.move('b', 'up'); carryB(page, 25); page.drag('dragend', page.sections[1]); await page.answer(true); },
};

// Takes b by its grip and holds it over the page at y.
function carryB(page, y = 0) {
    page.sections[1].draggable = true;
    page.drag('dragstart', page.sections[1]);
    page.drag('dragover', page.sections[0], y);
}

(async () => {
    const results = {};
    for (const [name, play] of Object.entries(cases)) {
        const page = open();
        // A move that was never sent leaves nothing to answer.
        await play(page).catch(error => { if (!(error instanceof TypeError)) throw error; });
        results[name] = await page.result();
    }
    process.stdout.write(JSON.stringify(results));
})();
