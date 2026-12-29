"""Browser smoke test: plays the staged WebAssembly client end to end against the real site.

Starts the site (Typebeat.Web, already built) on a throwaway PostgreSQL database, registers a player,
seeds two short generated maps, then drives headless Chrome (smoke.cjs) through what a player does: open
the site's link to a map (song select has both maps in it, and the map's song and picture come by
themselves, at the volume the map sets for its song), a whole play on autoplay to the results screen, a
play of the other map that is started before its song is there, sign in on the website, which signs the
game in, the realtime connections, a typed play whose score the site stores, and signing out and in from
either side. The invitation to the Discord comes with the results of that play. The editor and Import
must say that they are unavailable. Last, it imports the map's full package, video included, and plays
it on autoplay without the video loading, comes back on a Mac in a browser that stores nothing any more,
which the game says, and opens the map's link on a phone, which gets the classic player. It fails on any
page error, on a page that stops painting (a blocking wait the browser cannot finish), when anything
downloads a map's package, and on a score that does not reach the database.

    python3 src/Typebeat.Play/build.py --automation   build and stage a client the test can drive
    dotnet build typebeat-web.slnx -c Release         and the site and the seed tool
    python3 tests/BrowserSmoke/smoke.py

PostgreSQL is reached as TYPEBEAT_TEST_PG_ADMIN (an Npgsql connection string, as the wire-compat tests
take it), by default localhost:5432 as postgres/postgres, as in CI. Chrome is the installed Google
Chrome unless CHROME_PATH names another. Screenshots and logs go to .local/smoke.
"""
from pathlib import Path
import argparse
import io
import json
import os
import re
import secrets
import shutil
import socket
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
import zlib

here = Path(__file__).resolve().parent
root = here.parents[1]
parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('-c', '--configuration', default='Release', help='the configuration the site and the seed tool were built in')
parser.add_argument('--out', type=Path, default=root / '.local/smoke', help='where screenshots and logs go')
parser.add_argument('--keep', action='store_true', help='keep the database and the site files afterwards')
args = parser.parse_args()

PLAYWRIGHT_CORE = '1.66.1'

# The map: three lines over 14 s of silence. Plain words, so a typed play scores.
LINES = [(2000, ['smoke', 'test']), (5500, ['type', 'beat']), (9000, ['web', 'client'])]
WORD_MS = 1300
SONG_MS = 14000


def lyrics():
    """The [Lyrics] section, as the game's writer emits it (see tests/Typebeat.Web.Tests/SyntheticPackage.cs)."""
    rows = [json.dumps({'version': 2, 'song_end_ms': SONG_MS, 'granularity': 'Word'})]
    timed = []
    for start, line in LINES:
        spans = [{'text': w, 'start_ms': start + i * WORD_MS, 'end_ms': start + (i + 1) * WORD_MS, 'score': 1} for i, w in enumerate(line)]
        rows.append(json.dumps({'text': ' '.join(line), 'start_ms': start, 'end_ms': spans[-1]['end_ms'], 'words': spans}))
        timed += [{'text': s['text'], 'start': s['start_ms'], 'end': s['end_ms'], 'lineEnd': i == len(spans) - 1} for i, s in enumerate(spans)]
    return '\n'.join(rows), timed


def silent_mp3(seconds, title):
    """Silent MPEG-1 Layer III frames (128 kbps, 44.1 kHz, 417 bytes each) behind a small ID3v2.3 tag."""
    frame = b'\xff\xfb\x90\x00' + bytes(413)
    tag = title.encode()
    return b'ID3\x03\x00\x00' + bytes([0, 0, 0, len(tag)]) + tag + frame * int(seconds * 44100 / 1152)


def picture(width, height, blue=160):
    """A PNG with a colour that changes across it."""
    rows = b''.join(b'\0' + bytes(v for x in range(width) for v in (255 * x // width, 255 * y // height, blue)) for y in range(height))
    chunk = lambda kind, data: struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    return (b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0))
            + chunk(b'IDAT', zlib.compress(rows)) + chunk(b'IEND', b''))


def make_map(path, title):
    text, timed = lyrics()
    osu = '\n'.join([
        'type!beat file format v2', '',
        '[General]', 'AudioFilename: audio.mp3', 'AudioLeadIn: 0', 'PreviewTime: -1', 'Countdown: 0', 'SampleSet: None', '',
        '[Metadata]', f'Title:{title}', f'TitleUnicode:{title}', 'Artist:type!beat CI', 'ArtistUnicode:type!beat CI',
        'Creator:smoke', 'Version:Smoke', 'Tags:smoke test',
        # A volume of its own, as the editor's slider writes it.
        'AudioGain:2', '',
        '[Difficulty]', 'HPDrainRate:5', 'CircleSize:5', 'OverallDifficulty:5', 'ApproachRate:5', 'SliderMultiplier:1.4', 'SliderTickRate:1', '',
        # A video, which the browser neither downloads nor plays.
        '[Events]', '0,0,"background.png",0,0', 'Video,0,"video.mp4"', '',
        '[TimingPoints]', '0,500,4,2,0,100,1,0', '',
        '[Lyrics]', text, '',
    ])
    with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED) as z:
        z.writestr(f'type!beat CI - {title} (smoke) [Smoke].osu', osu)
        z.writestr('background.png', picture(640, 360, 16 * (len(title) % 16)))
        z.writestr('audio.mp3', silent_mp3(SONG_MS / 1000 + 1, title))
        # Not a real video: the browser never decodes one, and the site only needs its name.
        z.writestr('video.mp4', b'\x00\x00\x00\x18ftypmp42' + secrets.token_bytes(1 << 20))
    return timed


def npgsql(text):
    return {k.strip().lower(): v.strip() for k, v in (part.split('=', 1) for part in text.split(';') if '=' in part)}


admin = npgsql(os.environ.get('TYPEBEAT_TEST_PG_ADMIN', 'Host=localhost;Port=5432;Username=postgres;Password=postgres'))
pg_env = {**os.environ, 'PGHOST': admin.get('host', 'localhost'), 'PGPORT': admin.get('port', '5432'),
          'PGUSER': admin.get('username', 'postgres'), 'PGPASSWORD': admin.get('password', '')}


def psql(sql, database='postgres'):
    result = subprocess.run(['psql', '-v', 'ON_ERROR_STOP=1', '-tAq', '-d', database, '-c', sql], env=pg_env, capture_output=True, text=True)
    if result.returncode != 0:
        raise SystemExit(f'psql failed on {sql!r}: {result.stderr.strip()}')
    return result.stdout.strip()


def free_port():
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]


def playwright_path():
    """A playwright-core for smoke.cjs: one already installed, else this version into .local/smoke-node."""
    for candidate in [os.environ.get('NODE_PATH'), root / '.local/smoke-node/node_modules', root / '.local/node_modules']:
        if candidate and (Path(candidate) / 'playwright-core').is_dir():
            return str(candidate)
    prefix = root / '.local/smoke-node'
    subprocess.run(['npm', 'install', '--prefix', prefix, '--no-save', '--no-package-lock', '--no-audit', '--no-fund',
                    f'playwright-core@{PLAYWRIGHT_CORE}'], check=True)
    return str(prefix / 'node_modules')


def main():
    client = root / 'src/Typebeat.Web/wwwroot/client/main.js'
    if not client.exists():
        raise SystemExit('Build and stage the client first: python3 src/Typebeat.Play/build.py --automation')
    site = next(iter(sorted((root / f'src/Typebeat.Web/bin/{args.configuration}').glob('*/Typebeat.Web.dll'))), None)
    if site is None:
        raise SystemExit(f'Build the site first: dotnet build typebeat-web.slnx -c {args.configuration}')

    out = args.out.resolve()
    shutil.rmtree(out, ignore_errors=True)
    out.mkdir(parents=True)
    files = out / 'files'
    database = f'typebeat_smoke_{secrets.token_hex(4)}'
    connection = (f"Host={pg_env['PGHOST']};Port={pg_env['PGPORT']};Username={pg_env['PGUSER']};"
                  f"Password={pg_env['PGPASSWORD']};Database={database}")
    psql(f'CREATE DATABASE {database}')
    port = free_port()
    base = f'http://localhost:{port}'
    site_log = out / 'site.log'
    server = None
    try:
        # The site, as in development: it writes the email codes to its log.
        with open(site_log, 'w') as log:
            server = subprocess.Popen(['dotnet', site], cwd=root / 'src/Typebeat.Web', stdout=log, stderr=subprocess.STDOUT, env={
                **os.environ, 'ASPNETCORE_ENVIRONMENT': 'Development', 'ASPNETCORE_URLS': base,
                'TYPEBEAT_DB': connection, 'TYPEBEAT_FILE_ROOT': str(files)})
        for _ in range(600):
            if server.poll() is not None:
                raise SystemExit(f'The site exited ({server.returncode}); see {site_log}')
            try:
                if urllib.request.urlopen(f'{base}/health', timeout=2).status == 200:
                    break
            except (urllib.error.URLError, OSError):
                time.sleep(0.5)
        else:
            raise SystemExit(f'The site did not answer /health in 5 minutes; see {site_log}')

        # A player, registered as the game registers.
        username = f'smoke{secrets.token_hex(3)}'
        password = secrets.token_urlsafe(18)
        form = urllib.parse.urlencode({'user[username]': username, 'user[user_email]': f'{username}@example.test',
                                       'user[password]': password}).encode()
        request = urllib.request.Request(f'{base}/users', data=form, headers={'User-Agent': 'type!beat'})
        user_id = json.load(urllib.request.urlopen(request))['id']

        # The maps, both the player's.
        def seed(name, title):
            timed = make_map(out / name, title)
            seeded = subprocess.run(['dotnet', 'run', '--project', root / 'tools/seed', '-c', args.configuration, '--no-build', '--',
                                     out / name, '--owner', str(user_id), '--db', connection, '--files', files, '--out', out],
                                    check=True, capture_output=True, text=True).stdout
            number = int(re.search(r'Seeded set (\d+)', seeded).group(1))
            # Its cover, which the site makes from the picture when a map is uploaded.
            cover = files / f'covers/{number}/1/list@2x.jpg'
            cover.parent.mkdir(parents=True)
            cover.write_bytes(picture(300, 300))
            psql(f"UPDATE beatmapsets SET cover_key = 'covers/{number}/1' WHERE id = {number}", database)
            return timed, number

        timed, set_id = seed('smoke.osz', 'Browser Smoke Test')
        _, other_set_id = seed('other.osz', 'Second Smoke Test')
        print(f'Site {base}, player {username} ({user_id}), sets {set_id} and {other_set_id}')

        browser = subprocess.run(['node', here / 'smoke.cjs'], env={
            **os.environ, 'NODE_PATH': playwright_path(), 'SMOKE_BASE_URL': base, 'SMOKE_SET_ID': str(set_id), 'SMOKE_OTHER_SET_ID': str(other_set_id),
            'SMOKE_WORDS': json.dumps(timed), 'SMOKE_LENGTH_MS': str(SONG_MS), 'SMOKE_USERNAME': username,
            'SMOKE_PASSWORD': password, 'SMOKE_SITE_LOG': str(site_log), 'SMOKE_OUT': str(out),
            'SMOKE_FULL_PACKAGE': str(out / 'smoke.online.osz')})

        scores = int(psql(f'SELECT count(*) FROM scores WHERE user_id = {int(user_id)} AND web', database))
        print(f'Scores stored for the player: {scores}')
        if browser.returncode != 0 or scores < 1:
            raise SystemExit(f'Browser smoke test FAILED; screenshots and logs are in {out}')
        print('Browser smoke test passed.')
    finally:
        if server and server.poll() is None:
            server.terminate()
            try:
                server.wait(30)
            except subprocess.TimeoutExpired:
                server.kill()
        if not args.keep:
            psql(f'DROP DATABASE IF EXISTS {database} WITH (FORCE)')
            shutil.rmtree(files, ignore_errors=True)


if __name__ == '__main__':
    main()
