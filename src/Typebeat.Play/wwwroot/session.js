// Keeps the game signed in as whoever is signed in on the website, and signs out of both when either
// does. The site gives the game a token (src/Typebeat.Web/Endpoints/PlaySessionEndpoints.cs) and the
// game uses it (Game/BrowserSession.cs). The page asks when it opens, when the player comes back to
// it, since they may have signed in or out in another tab, and when the game needs a new token.
const path = '/play/session';
const retryAfter = 30000;

export function createSession(canvas) {
    let game = null;
    let named = canvas.dataset.user ?? '';  // who the page's header names
    let answer = {};                        // the site's latest
    let leaving = false;                    // signed out in the game, which the site has yet to hear
    let running = null;
    let again = false;
    let timer;

    async function send(method, body) {
        const response = await fetch(path, {
            method, body, signal: AbortSignal.timeout(10000), keepalive: method === 'DELETE',
            headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': canvas.dataset.csrf },
        });
        if (!response.ok) throw new Error(`${path} answered ${response.status}`);
        return response.text();
    }

    // The header above the game is the site's, so it is taken from the page as the site serves it now.
    async function nameInHeader(user) {
        if (user === named) return;
        const response = await fetch(location.href);
        const header = new DOMParser().parseFromString(await response.text(), 'text/html').querySelector('.nav-auth');
        if (!header) throw new Error(`The page answered ${response.status}`);
        document.querySelector('.nav-auth')?.replaceWith(header);
        named = user;
    }

    async function run() {
        while (again) {
            again = false;
            answer = {};
            try {
                if (leaving) {
                    await send('DELETE');
                    leaving = false;
                }
                const latest = await send('POST', JSON.stringify({ token: game.SessionToken() }));
                // Asked again meanwhile, by a sign-out in the game say: only the newest answer counts.
                if (again) continue;
                game.SetSession(latest);
                answer = JSON.parse(latest);
                await nameInHeader(String(answer.user_id ?? ''));
            } catch (error) {
                console.warn(error);
                later(retryAfter);
            }
        }
        running = null;
    }

    // Resolves once the game has the site's answer.
    function check() {
        again = true;
        return running ??= run();
    }

    function later(delay) {
        clearTimeout(timer);
        timer = setTimeout(check, delay);
    }

    async function open(page) {
        const url = `${page}?return=${encodeURIComponent(location.pathname + location.search)}`;
        // Inside another site's page the sign-in would not reach this frame: the game opens in its own tab.
        if (window.self !== window.top) window.open(url, '_blank', 'noopener');
        else location.assign(url);
    }

    return {
        // What the game starts with, asked while it is still downloading.
        async start() {
            if (!named) return null;
            try {
                return await send('POST', '{}');
            } catch (error) {
                console.warn(error);
                return null;
            }
        },

        // From here on the game is running, and the download may have taken a while.
        attach(program) {
            game = program;
            for (const event of ['focus', 'online']) addEventListener(event, () => later(50));
            document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') later(50); });
            return check();
        },

        imports: {
            renew: async () => { await check(); },
            // Signed in on the site already, after another device signed only the game out: no page to visit.
            // With an account that is refused, the settings page is where the player can do something about it.
            signIn: async () => {
                await check();
                if (!answer.access_token) await open(answer.error ? '/settings' : '/login');
            },
            register: () => open('/register'),
            signOut: () => {
                leaving = true;
                check();
            },
        },
    };
}
