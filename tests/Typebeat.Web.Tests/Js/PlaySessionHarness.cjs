const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/session.js');
    const { createSession } = await import('data:text/javascript;base64,' + fs.readFileSync(source).toString('base64'));
    const settle = () => new Promise(resolve => setTimeout(resolve, 80)); // past the 50 ms a check on focus waits

    // The site: who is signed in on it, and the requests it got. Its answers wait while it is held.
    const site = { user: '7', issued: 0, refusal: null, down: false, requests: [], held: null };
    // The page: its header, what the game was handed, and where the browser was sent.
    const page = { header: '7', given: [], token: null, wentTo: null };

    console.warn = () => { };
    const on = {};
    global.addEventListener = (name, handler) => { on[name] = handler; };
    global.location = { href: 'https://x/play?set=2', pathname: '/play', search: '?set=2', assign: url => { page.wentTo = url; } };
    global.document = {
        addEventListener: () => { },
        querySelector: () => ({ replaceWith: header => { page.header = header.user; } }),
    };
    global.DOMParser = class { parseFromString(html) { return { querySelector: () => ({ user: html }) }; } };
    global.window = { open: url => { page.wentTo = 'new tab ' + url; } };
    window.self = window.top = window;

    global.fetch = async (url, { method = 'GET', body } = {}) => {
        const ok = text => ({ ok: true, status: 200, text: async () => text });
        if (method === 'GET') return ok(site.user);
        site.requests.push(method);
        const asked = site.user; // answered as of when it was asked
        await site.held;
        if (site.down) throw new TypeError('Failed to fetch');
        if (method === 'DELETE') {
            site.user = '';
            return ok('');
        }
        const { token } = JSON.parse(body);
        const access_token = !asked || site.refusal ? null : token?.startsWith(asked + ':') ? token : `${asked}:${++site.issued}`;
        return ok(JSON.stringify({ access_token, user_id: asked ? Number(asked) : null, error: site.refusal }));
    };
    const program = {
        SessionToken: () => page.token,
        SetSession: answer => { page.token = JSON.parse(answer).access_token; page.given.push(page.token); },
    };
    const open = user => createSession({ dataset: { csrf: 'c', user } });

    // A signed-out page asks nothing before the game runs, and a site that cannot be asked stops nothing.
    assert.equal(await open('').start(), null);
    assert.deepEqual(site.requests, []);
    site.down = true;
    assert.equal(await open('7').start(), null);
    site.down = false;

    // The game starts signed in, and its token stays while it is good.
    const session = open('7');
    program.SetSession(await session.start());
    await session.attach(program);
    assert.deepEqual(page.given, ['7:1', '7:1']);

    // Another account signed in on the site, in another tab.
    site.user = '8';
    on.focus();
    await settle();
    assert.deepEqual([page.token, page.header], ['8:2', '8']);

    // Signing out in the game wins over an answer that was on its way, and signs out of the site.
    let release;
    site.held = new Promise(resolve => { release = resolve; });
    on.focus();
    await settle();
    site.requests = [];
    page.given = [];
    session.imports.signOut();
    release();
    await settle();
    assert.deepEqual([page.given, site.requests, page.header], [[null], ['DELETE', 'POST'], '']);

    // The site not hearing of a sign-out does not sign the player in again: it is told before it is asked.
    site.user = '7';
    on.focus();
    await settle();
    assert.equal(page.token, '7:3');
    site.down = true;
    page.given = [];
    session.imports.signOut();
    await settle();
    site.down = false;
    site.requests = [];
    on.online();
    await settle();
    assert.deepEqual([page.given, site.requests], [[null], ['DELETE', 'POST']]);

    // Sign in opens the site's page, which comes back here; in a frame, in a tab of its own.
    await session.imports.signIn();
    assert.equal(page.wentTo, '/login?return=%2Fplay%3Fset%3D2');
    window.top = {};
    await session.imports.register();
    assert.equal(page.wentTo, 'new tab /register?return=%2Fplay%3Fset%3D2');

    // Signed in on the site already, it only signs the game in.
    page.wentTo = null;
    site.user = '7';
    await session.imports.signIn();
    assert.deepEqual([page.token, page.wentTo], ['7:4', null]);

    // An account that is refused is signed in on the site all the same, whose settings say what to do.
    site.refusal = 'no';
    await session.imports.signIn();
    assert.deepEqual([page.token, page.header, page.wentTo], [null, '7', 'new tab /settings?return=%2Fplay%3Fset%3D2']);

    // A site that cannot be asked: its sign-in page, whatever it said before.
    site.down = true;
    await session.imports.signIn();
    assert.equal(page.wentTo, 'new tab /login?return=%2Fplay%3Fset%3D2');

    console.log(JSON.stringify({ ok: true }));
    process.exit(0); // the retry a failed request left behind is 30 s away
})().catch(error => { console.error(error); process.exit(1); });
