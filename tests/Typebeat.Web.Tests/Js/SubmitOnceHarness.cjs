// Drives the served wwwroot/js/submit-once.js with a stand-in window and clock, and prints which of the submits were let through.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const listeners = {};
let now = 1000;
const window = { addEventListener: (type, listener) => { listeners[type] = listener; } };
vm.runInNewContext(fs.readFileSync(path.join(path.dirname(process.argv[2]), 'submit-once.js'), 'utf8'), { window, WeakMap, Date: { now: () => now } });

const submit = (form, prevented = false) => {
    const event = { target: form, defaultPrevented: prevented, preventDefault() { this.defaultPrevented = true; } };
    listeners.submit(event);
    return !event.defaultPrevented;
};
const post = () => ({ method: 'post' }), search = { method: 'get' };

const doubleClick = post(), slow = post(), confirmed = post(), back = post();
const results = {
    doubleClick: [submit(doubleClick), submit(doubleClick)],
    anotherForm: [submit(post()), submit(post())],
    search: [submit(search), submit(search)],
    // Taken by another script, or refused in the page's own "are you sure", then sent for real.
    takenThenSent: [submit(confirmed, true), submit(confirmed)],
};
results.stillWaiting = [submit(slow), (now += 9999, submit(slow)), (now += 1, submit(slow))];
results.backButton = [submit(back), (listeners.pageshow({ persisted: false }), submit(back)), (listeners.pageshow({ persisted: true }), submit(back))];
process.stdout.write(JSON.stringify(results));
