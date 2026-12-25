"""Publish an already prepared browser port into the ASP.NET static asset tree."""
from pathlib import Path
import argparse
import base64
import gzip
import hashlib
import json
import shutil
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--automation', action='store_true', help='for tests/BrowserSmoke: include what it drives the game through (Automation.cs)')
args = parser.parse_args()

src = Path(__file__).resolve().parent
root = src.parents[1]
output = root / '.local/play/publish'
target = src.parent / 'Typebeat.Web/wwwroot/client'
if output.exists():
    shutil.rmtree(output)
# Without this site's commit in every assembly built here, a release that leaves the game alone leaves their names alone too,
# and a browser keeps them.
subprocess.run(['dotnet', 'publish', src / 'Typebeat.Play.csproj', '-c', 'Release', '-p:IncludeSourceRevisionInInformationalVersion=false',
                '-p:CompressionEnabled=false', f'-p:PlayAutomation={str(args.automation).lower()}', '-o', output], check=True)
assets = output / 'wwwroot'
required = [
    '_framework/dotnet.js', '_framework/Typebeat.Play.*wasm', '_framework/typebeat.Game.Rulesets.TypeBeat.*wasm',
    'main.js', 'logo.png', 'menu-background-4.jpg', 'sockets.js', 'host.js', 'gl.js', 'audio.js', 'storage.js', 'song-cache.js', 'library.js', 'preferences.js', 'session.js', 'play.css',
    'packs/core.pack', 'packs/fonts.pack', 'packs/samples.pack', 'packs/extra.pack', 'packs/shaders.pack', 'packs/notices.txt',
    'packs/char.bin.pack', 'packs/matrix.bin.pack', 'packs/sys.dic.pack', 'packs/unk.dic.pack',
]
for pattern in required:
    if not any(f.is_file() and f.stat().st_size for f in assets.glob(pattern)):
        raise SystemExit('Missing browser asset ' + pattern)
# sockets.js reaches into the runtime's own page side.
runtime = next(assets.glob('_framework/dotnet.runtime.*js')).read_text()
for name in ['Symbol.for("wasm ws_pending_receive_promise_queue")', 'Symbol.for("wasm cs_owned_js_handle")', 'getLength(){', 'peek(){', 'dequeue(){', 'isDone']:
    if name not in runtime:
        raise SystemExit(f'sockets.js no longer fits the .NET runtime: {name} is gone')
if target.exists():
    if not (target / 'main.js').exists():
        raise SystemExit('Refusing to replace an unrelated client folder')
    shutil.rmtree(target)
shutil.copytree(assets, target, ignore=shutil.ignore_patterns('*.pdb', '*.map', '*.br', '*.gz', '*.html'))

# The packs travel compressed, and main.js asks for each by the version the server works out from the file's content, so a browser
# keeps it until it changes (StaticAssetCaching.ForBrowserGame). The dictionary's are compressed already.
versions = {}
for pack in sorted((target / 'packs').glob('*.pack')):
    data = pack.read_bytes()
    if data[:4] == b'TBPK':
        data = gzip.compress(data, 6, mtime=0)
        pack.write_bytes(data)
    versions[pack.name.removesuffix('.pack')] = base64.urlsafe_b64encode(hashlib.sha256(data).digest()).decode().rstrip('=')
(target / 'packs.js').write_text(f'export default {json.dumps(versions, indent=4)};\n')
print('Staged', target)
