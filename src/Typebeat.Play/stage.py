"""Publish an already prepared browser port into the ASP.NET static asset tree."""
from pathlib import Path
import shutil
import subprocess

src = Path(__file__).resolve().parent
root = src.parents[1]
output = root / '.local/play/publish'
target = src.parent / 'Typebeat.Web/wwwroot/client'
if output.exists():
    shutil.rmtree(output)
subprocess.run(['dotnet', 'publish', src / 'Typebeat.Play.csproj', '-c', 'Release',
                '-p:CompressionEnabled=false', '-o', output], check=True)
assets = output / 'wwwroot'
required = [
    '_framework/dotnet.js', '_framework/Typebeat.Play.*wasm', '_framework/typebeat.Game.Rulesets.TypeBeat.*wasm',
    'main.js', 'logo.png', 'menu-background-4.jpg', 'host.js', 'gl.js', 'audio.js', 'storage.js', 'song-cache.js', 'preferences.js', 'play.css',
    'packs/core.pack', 'packs/extra.pack', 'packs/shaders.pack', 'packs/notices.txt',
    'packs/char.bin.pack', 'packs/matrix.bin.pack', 'packs/sys.dic.pack', 'packs/unk.dic.pack',
]
for pattern in required:
    if not any(f.is_file() and f.stat().st_size for f in assets.glob(pattern)):
        raise SystemExit('Missing browser asset ' + pattern)
if target.exists():
    if not (target / 'main.js').exists():
        raise SystemExit('Refusing to replace an unrelated client folder')
    shutil.rmtree(target)
shutil.copytree(assets, target, ignore=shutil.ignore_patterns('*.pdb', '*.map', '*.br', '*.gz', '*.html'))
print('Staged', target)
