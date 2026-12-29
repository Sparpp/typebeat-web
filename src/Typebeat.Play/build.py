"""Build from both gitlinks, including the resources package required on a clean runner."""
import argparse
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET

src = Path(__file__).resolve().parent
root = src.parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--pack-only', action='store_true', help='Only populate the local NuGet feed for the server tests')
parser.add_argument('--automation', action='store_true', help='Stage a client the browser smoke test can drive (see stage.py)')
parser.add_argument('--require-aot', action='store_true', help='Fail without the wasm-tools workload (see stage.py)')
args = parser.parse_args()

game = root / 'external/typebeat-osu/typebeat.Game/typebeat.Game.csproj'
resources = root / 'external/type-beat-assets/typebeat.Game.Resources/typebeat.Game.Resources.csproj'
if not game.is_file() or not resources.is_file():
    raise SystemExit('Run git submodule update --init external/typebeat-osu external/type-beat-assets first')
reference = ET.parse(game).find('.//PackageReference[@Include="typebeat.Game.Resources"]')
if reference is None or not reference.get('Version'):
    raise SystemExit('Missing resource version in the pinned game project')
version = reference.get('Version')
subprocess.run(['dotnet', 'pack', resources, '-c', 'Release', '-o', root / 'external/packages',
                f'-p:PackageVersion={version}', f'-p:Version={version}'], cwd=root, check=True)

if not args.pack_only:
    subprocess.run([sys.executable, src / 'prepare.py'], cwd=root, check=True)
    subprocess.run([sys.executable, src / 'stage.py', *(['--automation'] if args.automation else []), *(['--require-aot'] if args.require_aot else [])], cwd=root, check=True)
