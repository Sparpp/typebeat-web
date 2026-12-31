// Plays the browser client end to end against a running site, as a player would; see smoke.py, which
// prepares the site and the map and runs this. Every wait is on the game's own state (Program.Automation*
// in src/Typebeat.Play/Automation.cs, in a client staged with --automation), never on timings or screen
// positions.
//
// Environment: SMOKE_BASE_URL, SMOKE_SET_ID, SMOKE_OTHER_SET_ID, SMOKE_WORDS (JSON [{text, start, end, lineEnd}]), SMOKE_LENGTH_MS,
// SMOKE_USERNAME, SMOKE_PASSWORD, SMOKE_SITE_LOG, SMOKE_OUT, SMOKE_FULL_PACKAGE (the set with its video),
// and optionally CHROME_PATH.
const { chromium, devices } = require('playwright-core');
const fs = require('fs');
const path = require('path');

const env = process.env;
const base = env.SMOKE_BASE_URL;
const setId = Number(env.SMOKE_SET_ID);
const otherSetId = Number(env.SMOKE_OTHER_SET_ID);
const words = JSON.parse(env.SMOKE_WORDS);
const lengthMs = Number(env.SMOKE_LENGTH_MS);
const out = env.SMOKE_OUT;
// A page that does not paint for this long is a blocking wait that never returned (see docs/browser-port.md).
const longestFreezeMs = 10000;

const started = Date.now();
const seconds = () => ((Date.now() - started) / 1000).toFixed(1);
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const steps = [];
const problems = [];
const consoleLines = [];
const browserLog = fs.createWriteStream(path.join(out, 'browser.log'));

function note(line) {
    console.log(`[${seconds()}] ${line}`);
}

// How loud the page's audio plays a steady song at 0.4 of full level: as it is, at a map volume of 2, and at a map
// volume of 4 with the player's own at a half. The last is 0.5: the song is cut off at full level, then turned down.
async function mapVolume() {
    const { createAudio } = await import('/client/audio.js');
    const frames = 96000;
    const wav = new DataView(new ArrayBuffer(44 + frames * 4));
    const text = (at, value) => [...value].forEach((c, i) => wav.setUint8(at + i, c.charCodeAt(0)));
    text(0, 'RIFF'); wav.setUint32(4, 36 + frames * 4, true); text(8, 'WAVEfmt ');
    wav.setUint32(16, 16, true); wav.setUint16(20, 1, true); wav.setUint16(22, 2, true); wav.setUint32(24, 48000, true);
    wav.setUint32(28, 192000, true); wav.setUint16(32, 4, true); wav.setUint16(34, 16, true); text(36, 'data'); wav.setUint32(40, frames * 4, true);
    for (let i = 0; i < frames * 2; i++)
        wav.setInt16(44 + i * 2, 0.4 * 32767, true);

    let audio, song;
    await new Promise(decoded => {
        audio = createAudio({ Decoded: decoded });
        song = audio.decode(new Uint8Array(wav.buffer));
    });
    async function heard(scale, volume) {
        const voice = audio.createVoice(song, 0, true, scale);
        audio.setVoice(voice, volume, 0, 1);
        audio.playVoice(voice, 0.5, 1, false, 0);
        // The first sound can take a while to be heard on a busy computer.
        const level = new Float64Array(2);
        for (let i = 0; i < 100 && !level[0]; i++) {
            await new Promise(resolve => setTimeout(resolve, 100));
            audio.amplitudes(voice, level);
        }
        await new Promise(resolve => setTimeout(resolve, 300));
        audio.amplitudes(voice, level);
        audio.disposeVoice(voice);
        return level[0];
    }
    const levels = { plain: await heard(1, 1), doubled: await heard(2, 1), cutOff: await heard(4, 0.5) };
    await audio.context.close();
    return levels;
}

async function main() {
    const browser = await chromium.launch({
        ...(env.CHROME_PATH ? { executablePath: env.CHROME_PATH } : { channel: 'chrome' }),
        headless: true,
        args: ['--enable-unsafe-swiftshader', '--autoplay-policy=no-user-gesture-required', '--use-angle=swiftshader'],
    });

    try {
        // What the game asks the site for: map packages, which it never is to, and the files of songs.
        const downloads = [];
        const songFiles = [];
        // A page in a browser profile of its own (its own storage), watched as the test reads it.
        async function openPage() {
            const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
            const opened = await context.newPage();
            opened.on('console', message => {
                const line = `[${seconds()}] ${message.type()}: ${message.text()}`;
                consoleLines.push(line);
                browserLog.write(line + '\n');
            });
            opened.on('pageerror', error => problems.push(`Uncaught error in the page: ${error.message.slice(0, 1000)}`));
            opened.on('request', request => {
                if (/\/beatmapsets\/\d+\/download/.test(request.url()))
                    downloads.push(request.url());
                if (/\/play\/library\/\d+\/|\/covers\//.test(request.url()))
                    songFiles.push(new URL(request.url()).pathname);
            });

            // Measures the longest stretch the page went without painting, from when it is armed.
            await opened.addInitScript(() => {
                const frames = window.__smokeFrames = { armed: false, last: 0, longest: 0 };
                const tick = time => {
                    if (frames.armed && frames.last)
                        frames.longest = Math.max(frames.longest, time - frames.last);
                    frames.last = time;
                    requestAnimationFrame(tick);
                };
                requestAnimationFrame(tick);
            });
            return opened;
        }
        let page = await openPage();

        // Signs in on the site's sign-in page, with the emailed code the site logs in development.
        async function signIn(tab) {
            const codes = () => fs.readFileSync(env.SMOKE_SITE_LOG, 'utf8').match(/code: \d+/g) || [];
            const before = codes().length;
            await tab.fill('#Login', env.SMOKE_USERNAME);
            await tab.fill('#Password', env.SMOKE_PASSWORD);
            await tab.click('form:has(#Password) button[type=submit]');
            await tab.waitForURL('**/verify');
            for (let i = 0; i < 40 && codes().length === before; i++)
                await sleep(250);
            if (codes().length === before)
                throw new Error('sign in: the site sent no verification code');
            await tab.fill('#Code', codes().pop().slice('code: '.length));
            await tab.click('form:has(#Code) button[type=submit]');
        }

        // The player is back in the game's tab, whose header is to say what the site's now does.
        async function backToTheGame(header) {
            await page.bringToFront();
            await page.evaluate(() => dispatchEvent(new Event('focus')));
            await untilHeader(header);
        }
        const untilHeader = shown => page.waitForFunction(text => document.querySelector('.nav-auth').textContent.includes(text), shown, { timeout: 30000 });

        const shot = name => page.screenshot({ path: path.join(out, `${name}.png`) }).catch(() => { });
        // Calls one of the client's exports (main.js keeps the runtime on globalThis.typebeat).
        const call = (method, ...args) => page.evaluate(async ([method, args]) => {
            if (!globalThis.typebeat?.runtime)
                return null;
            const exports = await globalThis.typebeat.runtime.getAssemblyExports('Typebeat.Play.dll');
            return exports.Typebeat.Play.Program[method](...args);
        }, [method, args]);
        const state = async () => {
            const json = await call('AutomationState').catch(() => null);
            return json ? JSON.parse(json) : null;
        };

        // A screen that was gone back to is the current one before it takes keys, which it does from the game's next frame on.
        // The game draws one for each of the page's, and the first of these can come before the game's.
        const untilItTakesKeys = () => page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));

        async function until(step, predicate, timeoutMs) {
            const from = Date.now();
            let last = null;
            while (Date.now() - from < timeoutMs) {
                last = await state();
                // A first visit opens the first-run setup; a player closes it to get to the map.
                if (last?.firstRun) {
                    await page.keyboard.press('Escape');
                    await sleep(1000);
                    continue;
                }
                if (last && predicate(last)) {
                    await untilItTakesKeys();
                    steps.push({ step, seconds: Number(seconds()) });
                    note(`${step}: ok`);
                    return last;
                }
                if (problems.length)
                    break;
                await sleep(250);
            }
            await shot(`failed-${steps.length + 1}`);
            throw new Error(`${step}: not reached in ${Math.round((Date.now() - from) / 1000)} s (game state ${JSON.stringify(last)})`);
        }

        const linesSince = index => consoleLines.slice(index).join('\n');
        async function untilLog(step, pattern, failure, timeoutMs, from = 0) {
            const begin = Date.now();
            while (Date.now() - begin < timeoutMs) {
                const text = linesSince(from);
                if (failure && failure.test(text))
                    throw new Error(`${step}: ${text.match(failure)[0]}`);
                if (pattern.test(text)) {
                    steps.push({ step, seconds: Number(seconds()) });
                    note(`${step}: ok`);
                    return;
                }
                await sleep(250);
            }
            await shot(`failed-${steps.length + 1}`);
            throw new Error(`${step}: no log line matching ${pattern} in ${Math.round(timeoutMs / 1000)} s`);
        }

        // 1. The site's link to a map: the client boots, with every map of the site in it, and opens that one. The
        // page runs slower meanwhile, as on a slow computer: song select then opens ahead of the game's library. The first
        // answer to one of its big downloads breaks off.
        let brokeOff = false;
        await page.route(url => url.pathname.endsWith('/packs/core.pack'), async route => {
            brokeOff = true;
            await route.abort('connectionreset');
        }, { times: 1 });
        await page.goto(`${base}/play?set=${setId}`);
        await until('boot', s => s.screen, 180000);
        if (!brokeOff) throw new Error('boot: core.pack was not asked for');
        const speed = await page.context().newCDPSession(page);
        await speed.send('Emulation.setCPUThrottlingRate', { rate: 4 });
        const opened = await until('open the linked map', s => s.screen === 'SoloSongSelect' && s.beatmapSet === setId, 180000);
        await speed.send('Emulation.setCPUThrottlingRate', { rate: 1 });
        await until("the map's song arrives", s => s.beatmapSet === setId && s.songLength > lengthMs - 1000, 30000);
        await until('every map is in song select', s => s.songs === 2, 30000);
        // ... of which only the one that is open is fetched, without its video, and the other shown with its cover.
        if (!opened.setFiles?.length || opened.setFiles.some(name => /\.mp4$/i.test(name)))
            throw new Error(`the map's files: the set holds ${JSON.stringify(opened.setFiles)}`);
        const fetched = (start, kind) => songFiles.filter(file => file.startsWith(start) && file.endsWith(kind)).length;
        for (let i = 0; i < 80 && !(fetched(`/play/library/${setId}/`, '.png') && fetched(`/covers/${otherSetId}/`, '.jpg')); i++)
            await sleep(250);
        await sleep(1500);
        await shot('1-song-select');
        if (fetched('/play/library/', '.png') !== 1 || fetched('/play/library/', '.mp3') !== 1 || !fetched(`/covers/${otherSetId}/`, '.jpg')
            || fetched(`/play/library/${otherSetId}/`, '') || fetched('', '.mp4'))
            throw new Error(`the map's files: song select fetched ${JSON.stringify(songFiles)}`);
        steps.push({ step: "the map's files, and no others", seconds: Number(seconds()) });
        note("the map's files, and no others: ok");
        // ... and at the volume the map sets for its song (the smoke map's is 2).
        await untilLog("the map's volume", /Audio gain 2x applied/, /Failed to apply the map's audio gain[^\n]*/, 30000);
        const levels = await page.evaluate(mapVolume);
        if (Math.abs(levels.plain - 0.4) > 0.02 || Math.abs(levels.doubled - 0.8) > 0.02 || Math.abs(levels.cutOff - 0.5) > 0.02)
            throw new Error(`the map's volume: a song at 0.4 was heard at ${JSON.stringify(levels)}`);
        steps.push({ step: "the map's volume, as heard", seconds: Number(seconds()) });
        note("the map's volume, as heard: ok");
        await page.evaluate(() => window.__smokeFrames.armed = true);

        // 2. A whole play on autoplay, to the results screen. While the library is being read, a press only
        // picks the song.
        for (let i = 0; i < 20 && (await state())?.screen === 'SoloSongSelect'; i++) {
            await page.keyboard.press('Control+Enter');
            await sleep(1000);
        }
        await until('autoplay to the results screen', s => s.screen === 'SoloResultsScreen', lengthMs + 90000);
        await shot('2-results');
        if (await page.isVisible('#discord-invitation'))
            throw new Error("the results of a replay: they came with the invitation, which is for a map of the player's own");
        await page.keyboard.press('Escape');
        await until('back to song select', s => s.screen === 'SoloSongSelect', 30000);

        // 3. The other map, started while its song is still on its way: the loading screen waits, with a bar.
        let release;
        const held = new Promise(resolve => release = resolve);
        await page.route(url => url.pathname.startsWith(`/play/library/${otherSetId}/`) && url.pathname.endsWith('.mp3'), async route => {
            await held;
            await route.continue();
        });
        await page.keyboard.press('ArrowRight');
        const other = await until('land on the other map', s => s.beatmapSet === otherSetId, 30000);
        if (other.songLength > 0)
            throw new Error(`land on the other map: its song was there already (${JSON.stringify(other)})`);
        await page.keyboard.press('Control+Enter');
        await until('wait for its song', s => s.screen === 'SoloPlayerLoader' && s.waitingForSong, 30000);
        await sleep(2500);
        await shot('2-waiting-for-the-song');
        if (!(await state()).waitingForSong)
            throw new Error('wait for its song: the loading screen went on without it');
        release();
        await until('play it once its song is there', s => s.screen === 'ReplayPlayer' && s.time > 1000 && s.songLength > lengthMs - 1000, 60000);
        await shot('2-playing-the-other-map');
        for (let i = 0; i < 20 && (await state())?.screen !== 'SoloSongSelect'; i++) {
            await page.keyboard.press('Escape');
            await sleep(1000);
        }
        await page.keyboard.press('ArrowLeft');
        await until('back to the linked map', s => s.screen === 'SoloSongSelect' && s.beatmapSet === setId && s.songLength > 0, 30000);

        // 4. Map making is for the installed game: an editor that is opened anyway says so, and closes.
        const unavailable = s => s.notices.includes('Unavailable in browser');
        await call('AutomationEdit');
        await until('the editor is unavailable', s => s.screen === 'SoloSongSelect' && unavailable(s), 30000);

        // 5. Signing in on the website, in another tab, signs the game in.
        const fromLine = consoleLines.length;
        const site = await page.context().newPage();
        await site.goto(`${base}/login`);
        await signIn(site);
        await site.waitForURL(`${base}/`);
        await backToTheGame(env.SMOKE_USERNAME);
        await until('signed in with the website', s => s.api === 'Online' && s.user === env.SMOKE_USERNAME, 60000);

        // 6. Every realtime connection the client opens comes up.
        const connecting = () => new Set([...linesSince(fromLine).matchAll(/(\w+) connecting\.\.\./g)].map(m => m[1]));
        const connected = () => new Set([...linesSince(fromLine).matchAll(/(\w+) connected!/g)].map(m => m[1]));
        for (let i = 0; i < 240; i++) {
            const missing = [...connecting()].filter(name => !connected().has(name));
            if (connecting().size && !missing.length)
                break;
            await sleep(250);
        }
        const missing = [...connecting()].filter(name => !connected().has(name));
        if (!connecting().size || missing.length)
            throw new Error(`realtime connections: ${connecting().size ? `${missing.join(', ')} did not connect` : 'none were opened'}`);
        steps.push({ step: `realtime connections (${[...connected()].join(', ')})`, seconds: Number(seconds()) });
        note(`realtime connections: ${[...connected()].join(', ')}`);

        // 7. A typed play, submitted to the site. The page stalls once, and the play is to catch up with the song.
        const playFrom = consoleLines.length;
        await page.keyboard.press('Enter');
        await until('start a play', s => s.screen === 'SoloPlayer', 90000);
        await untilLog('score token', /Score submission token retrieved/, /Score will not be submitted[^\n]*|Score submission disabled[^\n]*/, 60000, playFrom);
        let next = 0;
        const typingStarted = Date.now();
        while (Date.now() - typingStarted < lengthMs + 60000 && next < words.length) {
            const s = await state();
            if (!s || s.screen !== 'SoloPlayer')
                break;
            // Each word as it comes up; without the game's clock, one word a second from the start.
            const now = s.time ?? (Date.now() - typingStarted);
            if (now >= words[next].start - 100) {
                await page.keyboard.type(words[next].text + (words[next].lineEnd ? '' : ' '), { delay: 35 });
                if (next++ === 0)
                    await page.evaluate(() => { for (const end = performance.now() + 1000; performance.now() < end;); });
            }
            else
                await sleep(50);
        }
        await untilLog('score submitted', /Score submission completed!/, /Score was not submitted[^\n]*|skipping score submission[^\n]*|Score submission cancelled[^\n]*/, lengthMs + 90000, playFrom);
        await until('the results of the play', s => s.screen === 'SoloResultsScreen', 30000);
        await page.waitForSelector('#discord-invitation', { state: 'visible', timeout: 10000 });
        await sleep(3000);
        await shot('3-submitted');
        steps.push({ step: 'the invitation with the first cleared map', seconds: Number(seconds()) });
        note('the invitation with the first cleared map: ok');
        await page.keyboard.press('Escape');
        await until('leave the results', s => s.screen === 'SoloSongSelect', 30000);
        if (await page.isVisible('#discord-invitation'))
            throw new Error('leave the results: the invitation stayed');

        // The same set from a file takes the place of the site's. It is still the site's map, though this one was played.
        await call('AutomationImport', fs.readFileSync(env.SMOKE_FULL_PACKAGE).toString('base64'), 'smoke.osz');
        const copied = s => s.screen === 'SoloSongSelect' && s.beatmapSet === setId && s.setFiles?.includes('video.mp4') && s.songs === 2 && s.songLength > 0;
        await until('import a map that was played', copied, 120000);

        const frames = await page.evaluate(() => window.__smokeFrames);
        steps.push({ step: `longest time without a frame: ${(frames.longest / 1000).toFixed(1)} s`, seconds: Number(seconds()) });
        if (frames.longest > longestFreezeMs)
            problems.push(`The page froze for ${(frames.longest / 1000).toFixed(1)} s: a blocking wait the browser cannot finish (see docs/browser-port.md)`);

        // On the next visit the copy and the play are still there, without another look at the site's files. What changed
        // is saved a moment later.
        await sleep(3000);
        songFiles.length = 0;
        await page.goto(`${base}/play?set=${setId}`);
        await until('the next visit', copied, 180000);
        if (songFiles.some(file => file.startsWith(`/play/library/${setId}`)))
            throw new Error(`the next visit: the map from the file was fetched again (${JSON.stringify(songFiles)})`);
        const plays = await call('AutomationPlays');
        if (plays !== 1)
            throw new Error(`the next visit: the game remembers ${plays} plays of the map`);

        // 8. Signing out of the website signs the game out, and the game's own sign-in is the website's.
        await site.reload();
        await site.evaluate(() => document.querySelector('form[action="/logout"]').submit());
        await site.waitForFunction(() => !document.querySelector('form[action="/logout"]'));
        await backToTheGame('sign in');
        await until('signed out with the website', s => s.api === 'Offline', 30000);
        await call('AutomationSignIn');
        await page.waitForURL('**/login?*');
        const asked = new URL(page.url()).searchParams.get('return');
        if (asked !== `/play?set=${setId}`)
            throw new Error(`sign in from the game: it would come back to ${asked}`);

        // 9. A sign-in that comes back to the game, in a fresh profile, starts it signed in. Signing out
        // there signs out of the website.
        await page.context().close();
        page = await openPage();
        await page.goto(`${base}/login?return=/play`);
        await signIn(page);
        await page.waitForURL(`${base}/play`);
        await until('boot a fresh profile, signed in', s => s.screen === 'MainMenu' && !s.firstRun && s.api === 'Online' && s.user === env.SMOKE_USERNAME, 180000);
        await call('AutomationSignOut');
        await until('sign out', s => s.api === 'Offline', 30000);
        await untilHeader('sign in');
        if ((await (await page.request.get(`${base}/`)).text()).includes('action="/logout"'))
            throw new Error('sign out: the website is still signed in');

        // 10. The main menu's Import says that it is unavailable. The first key only opens the menu.
        for (let i = 0; i < 20 && !unavailable(await state()); i++) {
            await page.keyboard.press('i');
            await sleep(500);
        }
        await until('import is unavailable', s => s.screen === 'MainMenu' && unavailable(s), 1000);

        // 11. A set that does hold a video, imported from a file, plays with its background and no video.
        await call('AutomationImport', fs.readFileSync(env.SMOKE_FULL_PACKAGE).toString('base64'), 'smoke.osz');
        await until('import the set with its video', s => s.screen === 'SoloSongSelect' && s.setFiles?.includes('video.mp4'), 120000);
        // Song select can still be settling on the set it was just handed and miss a key press; it is
        // pressed again until the play starts. Autoplay plays in a replay player.
        for (let i = 0, pressed = 0; i < 160; i++) {
            const screen = (await state())?.screen;
            if (screen !== 'SoloSongSelect')
                break;
            if (Date.now() - pressed > 3000) {
                await page.keyboard.press('Control+Enter');
                pressed = Date.now();
            }
            await sleep(250);
        }
        await until('play the set with a video on autoplay', s => s.screen === 'ReplayPlayer', 90000);
        // Through the start of the play, while the storyboard (and its video, on the desktop) loads.
        let videos = 0;
        for (let i = 0; i < 16 && (await state())?.screen === 'ReplayPlayer'; i++) {
            videos = Math.max(videos, await call('AutomationVideos'));
            await sleep(250);
        }
        await shot('4-video-set');
        if (videos !== 0)
            throw new Error(`video not loaded: ${videos} videos were drawn during the play`);
        steps.push({ step: 'video not loaded', seconds: Number(seconds()) });
        note('video not loaded: ok');
        await until('the set with a video to the results screen', s => s.screen === 'SoloResultsScreen', lengthMs + 90000);

        // 12. The same profile on a Mac, in a browser that has stopped storing anything. The gestures that an earlier visit
        // has on Ctrl move to Command, and the game says once that nothing is stored.
        const refusing = "Your browser is not storing type!beat's data. Settings and scores on this computer are gone when you close the tab";
        if ((await state()).notices.includes(refusing))
            throw new Error('a browser that stores the data: the game says that it does not');
        await sleep(4000); // everything so far is stored
        const gestures = await call('AutomationGestures');
        await page.addInitScript(() => {
            Object.defineProperty(navigator, 'platform', { get: () => 'MacIntel' });
            IDBObjectStore.prototype.put = function() { this.transaction.abort(); };
        });
        await page.goto(`${base}/play`);
        await until('the browser stores nothing', s => s.screen === 'MainMenu' && s.notices.includes(refusing), 180000);
        await shot('5-nothing-stored');
        await sleep(8000);
        const told = (await state()).notices.filter(text => text === refusing).length;
        if (told !== 1)
            throw new Error(`the browser stores nothing: the game says so ${told} times`);
        const onMac = await call('AutomationGestures');
        if (gestures !== 'Control+BackSpace Control+A' || onMac !== 'Super+BackSpace Super+A')
            throw new Error(`the gestures of a play on a Mac: ${gestures} became ${onMac}`);
        steps.push({ step: 'the gestures of a play on a Mac', seconds: Number(seconds()) });
        note('the gestures of a play on a Mac: ok');

        // 13. A phone, whose own keyboard the game cannot read, gets the classic player, open on the same map.
        const phone = await (await browser.newContext({ ...devices['Pixel 7'] })).newPage();
        const game = [];
        phone.on('request', request => {
            if (/\/client\/(packs\/|_framework\/|menu-background)/.test(request.url()))
                game.push(request.url());
        });
        await phone.goto(`${base}/play?set=${setId}`, { waitUntil: 'commit' });
        await phone.waitForURL(url => url.searchParams.get('classic') === '1' && url.searchParams.get('set') === String(setId), { timeout: 30000 });
        await phone.waitForSelector('#tb-stage:not([hidden])', { timeout: 30000 });
        await phone.screenshot({ path: path.join(out, '6-phone.png') }).catch(() => { });
        if (game.length)
            throw new Error(`classic player on a phone: the page also downloaded ${game.join(', ')}`);
        steps.push({ step: 'classic player on a phone', seconds: Number(seconds()) });
        note('classic player on a phone: ok');

        if (downloads.length)
            problems.push(`The game downloaded map packages: ${downloads.join(', ')}`);
    }
    catch (error) {
        problems.push(error.message);
    }
    finally {
        await browser.close();
    }
}

main().then(() => {
    const unhandled = consoleLines.filter(line => /unhandled (error|exception)/i.test(line));
    for (const line of unhandled.slice(0, 5))
        problems.push(`The game reported an unhandled error: ${line.slice(0, 500)}`);
    fs.writeFileSync(path.join(out, 'browser-report.json'), JSON.stringify({ steps, problems }, null, 2));
    browserLog.end();
    for (const problem of problems)
        console.error(`FAILED: ${problem}`);
    process.exit(problems.length ? 1 : 0);
});
