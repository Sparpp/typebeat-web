// Keep only small, non-sensitive preferences in the Play cookie. The complete
// configuration, key bindings, credentials and library never go in the cookie.
const keys = {
    '/data/typebeat/game.ini': ['ShowFirstRunSetup', 'VolumeInactive', 'HitsoundVolume', 'HitsoundVolumeSeeded', 'AudioOffset',
        'DimLevel', 'ShowStoryboard', 'PreferNoVideo', 'MenuCursorSize', 'CursorRotation',
        'GameplayLeaderboard', 'ShowFpsDisplay', 'AutomaticallyAdjustBeatmapOffset'],
    '/data/typebeat/framework.ini': ['VolumeUniversal', 'VolumeMusic', 'VolumeEffect', 'Locale'],
};
const name = 'tb_play_prefs=';
const valid = value => typeof value === 'string' && /^[a-zA-Z0-9._+-]{0,32}$/.test(value);

export function preferences() {
    let values = {};
    try {
        const cookie = document.cookie.split('; ').find(item => item.startsWith(name));
        if (cookie) {
            const parsed = JSON.parse(decodeURIComponent(cookie.slice(name.length)));
            if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) values = parsed;
        }
        // Written by the game before the cookie kept this too. Without it the game sets the volume anew.
        if (values.HitsoundVolume) values.HitsoundVolumeSeeded ??= 'True';
    } catch { /* A malformed or blocked cookie should not prevent startup. */ }

    return {
        save(path, data) {
            if (!Object.hasOwn(keys, path)) return;
            const lines = new TextDecoder().decode(data.slice()).split(/\r?\n/);
            let changed = false;
            for (const line of lines) {
                const [key, value] = line.split(' = ');
                if (!keys[path].includes(key) || !valid(value) || values[key] === value) continue;
                values[key] = value;
                changed = true;
            }
            if (!changed) return;
            try {
                const json = JSON.stringify(values, Object.values(keys).flat());
                document.cookie = name + encodeURIComponent(json) + '; Path=/play; Max-Age=31536000; SameSite=Lax'
                    + (location.protocol === 'https:' ? '; Secure' : '');
            } catch { /* IndexedDB still works when cookies are blocked. */ }
        },
        restore(restore, present) {
            for (const [path, allowed] of Object.entries(keys)) {
                if (present.has(path)) continue;
                const lines = allowed.filter(key => valid(values[key])).map(key => key + ' = ' + values[key]);
                if (lines.length) restore(path, new TextEncoder().encode(lines.join('\n') + '\n'));
            }
        },
    };
}
