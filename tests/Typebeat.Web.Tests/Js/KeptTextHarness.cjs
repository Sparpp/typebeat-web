// Drives the served wwwroot/js/kept-text.js through the pages one tab opens in turn, and prints what stands in the text boxes.
'use strict';
const fs = require('fs'), path = require('path'), vm = require('vm');

const script = fs.readFileSync(path.join(path.dirname(process.argv[2]), 'kept-text.js'), 'utf8');
const site = 'https://site.test';

function tab() {
    const stored = new Map();
    const sessionStorage = { getItem: k => (stored.has(k) ? stored.get(k) : null), setItem: (k, v) => stored.set(k, v), removeItem: k => stored.delete(k) };

    // `boxes` are the page's text boxes by the handler of their form, with the text the site rendered in them; `refused` names
    // the one whose text the site has just refused.
    return function open(pathname, user, boxes = {}, refused = null) {
        const listeners = {}, areas = Object.entries(boxes).map(([handler, value]) => {
            const form = { action: `${site}${pathname}?handler=${handler}`, querySelector: () => area };
            const details = { open: false }, heard = [];
            const area = {
                form, value, details, hasAttribute: () => handler === refused, closest: () => details,
                addEventListener: (_, f) => heard.push(f), type(text) { area.value = text; heard.forEach(f => f()); },
            };
            return area;
        });
        vm.runInNewContext(script, {
            URL, console, sessionStorage, location: { pathname },
            window: { addEventListener: (type, f) => { listeners[type] = f; } },
            document: { querySelector: () => (user ? { getAttribute: () => user } : null), querySelectorAll: () => areas },
        });
        const box = handler => areas.find(a => a.form.action.endsWith('=' + handler));
        return {
            box,
            send(handler, text, prevented = false) {
                box(handler).type(text);
                listeners.submit({ target: box(handler).form, defaultPrevented: prevented });
            },
            shows: () => areas.map(a => a.value).join('|'),
            unfolded: () => areas.map(a => a.details.open).join('|'),
        };
    };
}

const map = '/beatmapsets/7', me = '/users/5';
const both = () => ({ Comment: '', Description: 'old' });

function sessionEnded(handler) {
    const open = tab();
    open(map, me, both()).send(handler, 'mine');
    open('/login', null);
    return open;
}

const results = {};

let open = sessionEnded('Comment');
let page = open(map, me, both());
results.comment = page.shows();
results.unfolded = page.unfolded();
results.reloaded = open(map, me, both()).shows();
page.box('Comment').type('mine, edited');
results.reloadedAfterEditing = open(map, me, both()).shows();
page.send('Comment', 'mine, edited');
results.accepted = [open(map, me, both()).shows(), (open('/login', null), open(map, me, both()).shows())].join(' then ');

results.description = sessionEnded('Description')(map, me, both()).shows();

open = sessionEnded('Comment');
results.anotherMap = open('/beatmapsets/8', me, both()).shows();
results.stillSignedOut = open(map, null).shows();
results.afterThose = open(map, me, both()).shows();

open = sessionEnded('Comment');
results.anotherAccount = [open(map, '/users/6', both()).shows(), open(map, me, both()).shows()].join(' then ');

// Sent and taken, on a page that then has no box (a report is answered with thanks); signing out later brings nothing back.
open = tab();
open(map, me, { Report: '' }).send('Report', 'mine');
open(map, me);
open('/login', null);
results.reported = open(map, me, { Report: '' }).shows();

// Too many comments: the page says so, and the text is there to be sent again.
open = tab();
open(map, me, both()).send('Comment', 'mine');
page = open(map, me, both(), 'Comment');
results.tooMany = page.shows();
page.send('Comment', 'mine');
results.tooManyAgain = open(map, me, both(), 'Comment').shows();
page.send('Comment', 'mine');
results.takenAtLast = open(map, me, both()).shows();

// The refusal is still in the address when the same page is opened later.
open = tab();
results.oldRefusal = open(map, me, both(), 'Comment').shows();

process.stdout.write(JSON.stringify(results));
