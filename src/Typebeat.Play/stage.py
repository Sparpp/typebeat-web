"""Publish an already prepared browser port into the ASP.NET static asset tree."""
import argparse
import base64
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--automation', action='store_true', help='for tests/BrowserSmoke: include what it drives the game through (Automation.cs)')
parser.add_argument('--no-aot', action='store_true', help='Skip WebAssembly AOT compilation even if wasm-tools is installed')
parser.add_argument('--require-aot', action='store_true', help='Fail if the dotnet wasm-tools workload is not installed')
args = parser.parse_args()

src = Path(__file__).resolve().parent
root = src.parents[1]
output = root / '.local/play/publish'
target = src.parent / 'Typebeat.Web/wwwroot/client'


def has_wasm_tools() -> bool:
    result = subprocess.run(['dotnet', 'workload', 'list'], capture_output=True, text=True)
    if result.returncode != 0:
        return False
    return bool(re.search(r'(?m)^\s*wasm-tools\b', result.stdout))


env_aot = os.environ.get('TYPEBEAT_WASM_AOT')
want_aot = not args.no_aot and env_aot != '0'
use_aot = False
if want_aot:
    if has_wasm_tools():
        use_aot = True
    elif args.require_aot or env_aot == '1':
        raise SystemExit('dotnet wasm-tools workload is required for AOT (install with: dotnet workload install wasm-tools)')
    else:
        print('Note: dotnet wasm-tools workload not installed; building interpreted WebAssembly client '
              '(install with: dotnet workload install wasm-tools).')

if output.exists():
    shutil.rmtree(output)
# Clear Typebeat.Play's own Release intermediates (linked/wasm/webcil/staticwebassets) so
# Webcil-wrapped DLLs can never go out of sync with AOT-compiled dotnet.native.wasm.
release_obj = src / 'obj/Release'
if release_obj.exists():
    shutil.rmtree(release_obj)

# Without this site's commit in every assembly built here, a release that leaves the game alone leaves their names alone too,
# and a browser keeps them.
publish_cmd = [
    'dotnet', 'publish', str(src / 'Typebeat.Play.csproj'), '-c', 'Release',
    '-p:IncludeSourceRevisionInInformationalVersion=false',
    '-p:CompressionEnabled=false',
    f'-p:PlayAutomation={str(args.automation).lower()}',
    '-o', str(output),
]
if use_aot:
    publish_cmd += [
        '-p:RunAOTCompilation=true',
        '-p:WasmBuildNative=true',
        '-p:WasmEnableSIMD=true',
        '-p:WasmNativeStrip=true',
    ]
    profile_gz = src / 'typebeat.aotprofile.gz'
    if profile_gz.is_file():
        profile = root / '.local/play/typebeat.aotprofile'
        profile.parent.mkdir(parents=True, exist_ok=True)
        with gzip.open(profile_gz, 'rb') as fin, profile.open('wb') as fout:
            shutil.copyfileobj(fin, fout)
        publish_cmd.append(f'-p:WasmAotProfilePath={profile}')
    print('Publishing WebAssembly client with Profile-Guided AOT + SIMD...')

subprocess.run(publish_cmd, check=True)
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
