"""Publish an already prepared browser port into the ASP.NET static asset tree."""
from pathlib import Path
import argparse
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
subprocess.run(['dotnet', 'publish', src / 'Typebeat.Play.csproj', '-c', 'Release',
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
print('Staged', target)
