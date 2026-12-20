// Plays the browser client end to end against a running site, as a player would; see smoke.py, which
// prepares the site and the map and runs this. Every wait is on the game's own state (Program.Automation*
// in src/Typebeat.Play/Automation.cs), never on timings or screen positions.
//
// Environment: SMOKE_BASE_URL, SMOKE_SET_ID, SMOKE_WORDS (JSON [{text, start, end, lineEnd}]), SMOKE_LENGTH_MS,
// SMOKE_USERNAME, SMOKE_PASSWORD, SMOKE_SITE_LOG, SMOKE_OUT, and optionally CHROME_PATH.
const { chromium } = require('playwright-core');
const fs = require('fs');
const path = require('path');

const env = process.env;
const base = env.SMOKE_BASE_URL;
const setId = Number(env.SMOKE_SET_ID);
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

async function main() {
    const browser = await chromium.launch({
        ...(env.CHROME_PATH ? { executablePath: env.CHROME_PATH } : { channel: 'chrome' }),
        headless: true,
        args: ['--enable-unsafe-swiftshader', '--autoplay-policy=no-user-gesture-required', '--use-angle=swiftshader'],
    });

    try {
        const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
        page.on('console', message => {
            const line = `[${seconds()}] ${message.type()}: ${message.text()}`;
            consoleLines.push(line);
            browserLog.write(line + '\n');
        });
        page.on('pageerror', error => problems.push(`Uncaught error in the page: ${error.message.slice(0, 1000)}`));

        // Measures the longest stretch the page went without painting, from when it is armed.
        await page.addInitScript(() => {
            const frames = window.__smokeFrames = { armed: false, last: 0, longest: 0 };
            const tick = time => {
                if (frames.armed && frames.last)
                    frames.longest = Math.max(frames.longest, time - frames.last);
                frames.last = time;
                requestAnimationFrame(tick);
            };
            requestAnimationFrame(tick);
        });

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

        // 1. The site's link to a map: the client boots, downloads the set from the site and opens it.
        await page.goto(`${base}/play?set=${setId}`);
        await until('boot', s => s.screen, 180000);
        await until('download and open the linked map', s => s.screen === 'SoloSongSelect' && s.beatmapSet === setId, 180000);
        await shot('1-song-select');
        await page.evaluate(() => window.__smokeFrames.armed = true);

        // 2. A whole play on autoplay, to the results screen.
        await page.keyboard.press('Control+Enter');
        await until('autoplay to the results screen', s => s.screen === 'SoloResultsScreen', lengthMs + 90000);
        await shot('2-results');
        await page.keyboard.press('Escape');
        await until('back to song select', s => s.screen === 'SoloSongSelect', 30000);

        // 3. Sign in, with the email code the site logs in development.
        const before = (fs.readFileSync(env.SMOKE_SITE_LOG, 'utf8').match(/code: \d+/g) || []).length;
        const fromLine = consoleLines.length;
        await call('AutomationLogin', env.SMOKE_USERNAME, env.SMOKE_PASSWORD);
        const signedIn = await until('sign in', s => s.api === 'RequiresSecondFactorAuth' || s.api === 'Online', 60000);
        if (signedIn.api === 'RequiresSecondFactorAuth') {
            // A code sent for this sign-in, else the one sent at registration, which is still valid.
            let codes = [];
            for (let i = 0; i < 40; i++) {
                codes = fs.readFileSync(env.SMOKE_SITE_LOG, 'utf8').match(/code: \d+/g) || [];
                if (codes.length > before)
                    break;
                await sleep(250);
            }
            const code = codes.length ? codes[codes.length - 1].slice('code: '.length) : null;
            if (!code)
                throw new Error('sign in: the site sent no verification code');
            await call('AutomationVerify', code);
            await until('verify the email code', s => s.api === 'Online', 60000);
        }

        // 4. Every realtime connection the client opens comes up.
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

        // 5. A typed play, submitted to the site.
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
                next++;
            }
            else
                await sleep(50);
        }
        await untilLog('score submitted', /Score submission completed!/, /Score was not submitted[^\n]*|skipping score submission[^\n]*|Score submission cancelled[^\n]*/, lengthMs + 90000, playFrom);
        await shot('3-submitted');

        const frames = await page.evaluate(() => window.__smokeFrames);
        steps.push({ step: `longest time without a frame: ${(frames.longest / 1000).toFixed(1)} s`, seconds: Number(seconds()) });
        if (frames.longest > longestFreezeMs)
            problems.push(`The page froze for ${(frames.longest / 1000).toFixed(1)} s: a blocking wait the browser cannot finish (see docs/browser-port.md)`);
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
