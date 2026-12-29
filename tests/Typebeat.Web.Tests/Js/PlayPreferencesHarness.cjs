const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

(async () => {
    const source = path.resolve(path.dirname(process.argv[2]), '../../../Typebeat.Play/wwwroot/preferences.js');
    const { preferences } = await import('data:text/javascript;base64,' + fs.readFileSync(source).toString('base64'));
    global.location = { protocol: 'https:' };
    global.document = { cookie: 'tb_play_prefs=%invalid' };

    const prefs = preferences();
    const game = '/data/typebeat/game.ini';
    const framework = '/data/typebeat/framework.ini';
    prefs.save(game, Buffer.from('ShowFirstRunSetup = False\r\nAudioOffset = -12.0\r\nToken = secret'));
    prefs.save(framework, Buffer.from('VolumeMusic = 0.42\nLocale = ja-JP'));
    assert.match(document.cookie, /Path=\/play; Max-Age=31536000; SameSite=Lax; Secure/);
    assert.doesNotMatch(document.cookie, /secret|Token/);

    const restored = {};
    preferences().restore((key, data) => { restored[key] = new TextDecoder().decode(data); }, new Set());
    assert.equal(restored[game], 'ShowFirstRunSetup = False\nAudioOffset = -12.0\n');
    assert.equal(restored[framework], 'VolumeMusic = 0.42\nLocale = ja-JP\n');

    // The game sets the hitsound volume to that of the effects once, and notes that it did.
    document.cookie = '';
    preferences().save(game, Buffer.from('HitsoundVolume = 0.2\nHitsoundVolumeSeeded = True'));
    const volumes = () => {
        const found = {};
        preferences().restore((key, data) => { found[key] = new TextDecoder().decode(data); }, new Set());
        return found[game].trim().split('\n').sort();
    };
    assert.deepEqual(volumes(), ['HitsoundVolume = 0.2', 'HitsoundVolumeSeeded = True']);
    document.cookie = 'tb_play_prefs=' + encodeURIComponent(JSON.stringify({ HitsoundVolume: '0.3' }));
    assert.deepEqual(volumes(), ['HitsoundVolume = 0.3', 'HitsoundVolumeSeeded = True']);

    // Existing full files take precedence. Never inject new INI lines from a modified cookie.
    document.cookie = 'tb_play_prefs=' + encodeURIComponent(JSON.stringify({
        Locale: 'en\nToken = bad', Token: 'value', ShowFirstRunSetup: 'True',
    }));
    preferences().restore(() => assert.fail('unexpected restore'), new Set([game]));
    console.log(JSON.stringify({ ok: true }));
})().catch(error => { console.error(error); process.exitCode = 1; });
