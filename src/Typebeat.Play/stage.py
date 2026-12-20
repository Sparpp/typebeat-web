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
subprocess.run(['dotnet','publish',src/'Typebeat.Play.csproj','-c','Release','-p:CompressionEnabled=false','-o',output],check=True)
assets = output/'wwwroot'
for required in ['_framework/dotnet.js','main.js','host.js','gl.js','audio.js','storage.js','play.css','packs/core.pack','packs/extra.pack','packs/shaders.pack']:
    if not (assets/required).is_file():
        raise SystemExit('Missing browser asset ' + required)
if target.exists():
    if not (target/'main.js').exists():
        raise SystemExit('Refusing to replace an unrelated client folder')
    shutil.rmtree(target)
shutil.copytree(assets,target,ignore=shutil.ignore_patterns('*.pdb','*.map','*.br','*.gz','*.html'))
print('Staged',target)
