"""Moves the game pin to a newer game commit and does everything that follows from it automatically.

    python3 src/Typebeat.Play/update.py                    move to the game's main
    python3 src/Typebeat.Play/update.py --ref <commit>     move to that commit, branch or tag
    python3 src/Typebeat.Play/update.py --sync             keep the game where it is; only bring the pins below in line

What is done here, in the working tree (nothing is committed):
  - external/typebeat-osu moves to the new commit;
  - when the game references another osu-framework release, src/Typebeat.Play/upstream.json moves to that
    release's tag (commit and archive digest); for a game that ships a patched osu-framework, the release
    is the one its build/framework/framework-package.json was built from;
  - when the game references another typebeat.Game.Resources version, external/type-beat-assets moves to
    the tag of that version, and the payload digest pinned for it in upstream.json is taken from what that
    tag builds (and reported, for a person to check against the official client);
  - every browser patch (prepare.py) is tried against the new code.

What is reported, for a person to look at, as Markdown (--report also writes it to a file):
  - browser patches that no longer apply, which stop the build until they are redone;
  - package references the game added or changed (the browser has no native libraries);
  - new blocking waits in the game's code (a browser tab has one thread, so a wait on work that
    needs the page can never finish: see docs/browser-port.md);
  - game files the website ports by hand (scoring, lyric timing and so on) that changed;
  - the aligner and the API models, when they changed (deploy and the wire-compat tests cover them).

The build, the tests and the browser smoke test (tests/BrowserSmoke) are run by the caller.
"""
from pathlib import Path
import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile

# Windows opens text files in its own code page unless told otherwise; the game's sources are UTF-8.
if sys.platform == 'win32' and not sys.flags.utf8_mode:
    raise SystemExit(subprocess.run([sys.executable, '-X', 'utf8', *sys.argv]).returncode)

src = Path(__file__).resolve().parent
root = src.parents[1]
game = root / 'external/typebeat-osu'
assets = root / 'external/type-beat-assets'
pins_file = src / 'upstream.json'
# The game projects the browser build compiles.
projects = ['typebeat.Game/typebeat.Game.csproj', 'typebeat.Game.Rulesets.TypeBeat/typebeat.Game.Rulesets.TypeBeat.csproj']
compiled = ('typebeat.Game/', 'typebeat.Game.Rulesets.TypeBeat/')
# Packages the browser build replaces (prepare.py): their references are rewritten, so a version
# change shows up as a patch that no longer applies or, for these three, moves a pin here.
replaced = {'ppy.osu.Framework', 'typebeat.Game.Resources', 'Realm', 'Kawazu', 'LibNMeCab.IpaDicBin'}
blocking = [
    (r'\.Wait\(', 'Wait()'),
    (r'\.WaitSafely\(\)', 'WaitSafely()'),
    (r'\.GetResultSafely\(\)', 'GetResultSafely()'),
    (r'\.GetAwaiter\(\)\.GetResult\(\)', 'GetAwaiter().GetResult()'),
    (r'\bThread\.Sleep\(', 'Thread.Sleep()'),
    (r'\bnew Thread\(', 'new Thread()'),
]

parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('--ref', default='main', help="the game commit, branch or tag to move to (default: the game's main)")
parser.add_argument('--from', dest='base', default='HEAD', help='the commit of this repository whose game pin the report starts from (default HEAD)')
parser.add_argument('--sync', action='store_true', help='do not move the game; only bring the framework and resources pins in line with it')
parser.add_argument('--report', type=Path, help='write the report here as Markdown')
args = parser.parse_args()


def git(*command, cwd=root, check=True):
    return subprocess.run(['git', *command], cwd=cwd, check=check, capture_output=True, text=True).stdout.strip()


def show(commit, path):
    """A file of the game at a commit, or None where it does not exist."""
    result = subprocess.run(['git', 'show', f'{commit}:{path}'], cwd=game, capture_output=True, text=True)
    return result.stdout if result.returncode == 0 else None


def packages(commit):
    found = {}
    for project in projects:
        for name, version in re.findall(r'<PackageReference Include="([^"]+)" Version="([^"]+)"', show(commit, project) or ''):
            found[name] = version
    return found


def release_version(commit):
    """The version the build reports for a game commit (as prepare.py works it out): YYYY.MDD.0 of its date in UTC."""
    stamp = subprocess.run(['git', 'log', '-1', '--format=%cd', '--date=format-local:%Y %m %d', commit], cwd=game, check=True,
                           capture_output=True, text=True, env={**os.environ, 'TZ': 'UTC'}).stdout.split()
    year, month, day = (int(x) for x in stamp)
    return f'{year}.{month}{day:02}.0'


def framework_pin(version):
    """The osu-framework release's commit (its tag) and the digest of its source archive."""
    tag = subprocess.run(['git', 'ls-remote', 'https://github.com/ppy/osu-framework', f'refs/tags/{version}'],
                         check=True, capture_output=True, text=True).stdout.split()
    if not tag:
        raise LookupError(f'osu-framework has no tag {version}')
    commit = tag[0]
    # Fetched as prepare.py fetches it, so the digest is of the same bytes.
    archive = subprocess.run(['curl', '-fLsS', f'https://codeload.github.com/ppy/osu-framework/tar.gz/{commit}'],
                             check=True, capture_output=True).stdout
    return {'version': version, 'commit': commit, 'sha256': hashlib.sha256(archive).hexdigest()}


def resources_payload(version):
    """Packs the resources at the assets checkout and returns the digest PlayAssets checks them against."""
    subprocess.run([sys.executable, src / 'build.py', '--pack-only'], cwd=root, check=True, capture_output=True, text=True)
    package = root / f'external/packages/typebeat.Game.Resources.{version}.nupkg'
    result = subprocess.run(['dotnet', 'run', '--project', root / 'tools/PlayAssets', '-c', 'Release', '--', '--payload-of', package],
                            cwd=root, check=True, capture_output=True, text=True)
    return result.stdout.strip().splitlines()[-1]


def mirrors(changed):
    """Website files that cite a changed game file: by its path, its full type name, or its file name."""
    names = {}
    for path in changed:
        if not path.endswith('.cs') or not path.startswith(compiled):
            continue
        project, rest = path.split('/', 1)
        names[path] = [re.escape(path), re.escape(project + '.' + rest[:-3].replace('/', '.')) + r'\b',
                       r'(?<![\w/.])' + re.escape(Path(path).name) + r'\b']
    if not names:
        return {}
    cited = {}
    for folder in ['src', 'tools', 'tests']:
        for file in (root / folder).rglob('*'):
            relative = file.relative_to(root).as_posix()
            if (file.suffix not in ('.cs', '.js', '.cjs', '.cshtml', '.py') or '/bin/' in relative or '/obj/' in relative
                    or relative.startswith(('src/Typebeat.Play/', 'src/Typebeat.Web/wwwroot/client/'))):
                continue
            text = file.read_text(errors='ignore')
            for path, patterns in names.items():
                if any(re.search(pattern, text) for pattern in patterns):
                    cited.setdefault(path, []).append(relative)
    return cited


def main():
    if not (game / 'typebeat.Game').is_dir():
        raise SystemExit('Run git submodule update --init --recursive first')
    pinned = git('ls-tree', args.base, 'external/typebeat-osu').split()[2]
    current = git('rev-parse', 'HEAD', cwd=game)

    if args.sync:
        target = current
    else:
        if git('rev-parse', '--is-shallow-repository', cwd=game) == 'true':
            git('fetch', '--quiet', '--unshallow', 'origin', cwd=game, check=False)
        git('fetch', '--quiet', 'origin', args.ref, cwd=game)
        target = git('rev-parse', 'FETCH_HEAD^{commit}', cwd=game)
        git('checkout', '--quiet', '--detach', target, cwd=game)

    report = []
    attention = []
    automatic = []
    changed_game = target != pinned
    if changed_game:
        commits = git('log', '--format=%h %s', f'{pinned}..{target}', cwd=game).splitlines()
        report.append(f'Moves the game from [{pinned[:7]}](https://github.com/Sparpp/typebeat/commit/{pinned}) to '
                      f'[{target[:7]}](https://github.com/Sparpp/typebeat/commit/{target}) ({len(commits)} commits); '
                      f'the browser build reports version {release_version(target)}.')
        report.append('')
        report.append('<details><summary>Game commits</summary>\n')
        report += [f'- {line}' for line in commits[:100]]
        if len(commits) > 100:
            report.append(f'- ... and {len(commits) - 100} more')
        report.append('\n</details>\n')
        automatic.append(f'Moved external/typebeat-osu to {target[:7]}.')

    # osu-framework: the pin follows the release the game references.
    pins = json.loads(pins_file.read_text())
    before, after = packages(pinned), packages(target)
    framework = after.get('ppy.osu.Framework')
    # A patched osu-framework (build/framework in the game) has a version of its own; the pin is the release it was built from.
    record = show(target, 'build/framework/framework-package.json')
    if framework and record:
        framework = json.loads(record)['upstreamTag']
    if framework and framework != pins['osu-framework']['version']:
        try:
            old = pins['osu-framework']['version']
            pins['osu-framework'] = framework_pin(framework)
            pins_file.write_text(json.dumps(pins, indent=2) + '\n')
            automatic.append(f'Moved osu-framework from {old} to {framework} '
                             f"([{pins['osu-framework']['commit'][:7]}](https://github.com/ppy/osu-framework/tree/{framework})) "
                             'in src/Typebeat.Play/upstream.json. Its browser patches are checked below; the WebGL, '
                             'Web Audio and threading code in src/Typebeat.Play/Framework is worth a look in a framework update.')
        except (LookupError, subprocess.CalledProcessError, OSError) as e:
            attention.append(f'The game now uses osu-framework {framework}, and its pin could not be moved: {e}')

    # typebeat.Game.Resources: the assets submodule follows the tag of the version the game references, and
    # the payload digest the packs are checked against is taken from what that tag builds, for a person to confirm.
    resources = after.get('typebeat.Game.Resources')
    pinned_resources = pins['typebeat.Game.Resources']
    if resources and resources != pinned_resources['version']:
        git('fetch', '--quiet', '--tags', 'origin', cwd=assets, check=False)
        tag = git('rev-parse', '--verify', '--quiet', f'refs/tags/{resources}^{{commit}}', cwd=assets, check=False)
        if not tag:
            attention.append(f'The game now uses typebeat.Game.Resources {resources}, and external/type-beat-assets has no tag '
                             'of that name to move to. Move the submodule to the commit that version was published from, then run '
                             'python3 src/Typebeat.Play/update.py --sync.')
        else:
            if tag != git('rev-parse', 'HEAD', cwd=assets):
                git('checkout', '--quiet', '--detach', tag, cwd=assets)
                automatic.append(f'Moved external/type-beat-assets to its tag {resources}, the resources version the game now uses.')
            try:
                payload = resources_payload(resources)
                old = dict(pinned_resources)
                pins['typebeat.Game.Resources'] = {'version': resources, 'payload': payload}
                pins_file.write_text(json.dumps(pins, indent=2) + '\n')
                attention.append(f"The resources moved from {old['version']} to {resources}, so the payload digest the packs are checked "
                                 f"against moved from `{old['payload'][:16]}…` to `{payload[:16]}…`, as built from the assets tag. "
                                 'Before merging, check that the embedded files match the official client of that version '
                                 '(docs/browser-port.md, Source and assets).')
            except subprocess.CalledProcessError as e:
                attention.append(f'The resources moved to {resources}, and their payload digest could not be worked out:\n'
                                 f'```\n{(e.stderr or e.stdout or str(e))[-2000:]}\n```')

    if before.get('Realm') != after.get('Realm') and after.get('Realm'):
        report.append(f"- Realm {before.get('Realm')} → {after['Realm']}. The browser runs the game's models on a managed "
                      'stand-in (src/Typebeat.Realm) with the part of Realm\'s API the game uses; the build fails if it now uses more.')

    # Packages the browser build compiles as they are.
    for name in sorted(set(before) | set(after)):
        if name in replaced or before.get(name) == after.get(name):
            continue
        if name not in before:
            attention.append(f'The game added the package {name} {after[name]}. It must run in WebAssembly (no native '
                             'libraries, no threads, no file system beyond the in-memory one); if it does not, it needs a '
                             'browser stand-in in prepare.py.')
        elif name not in after:
            automatic.append(f'The game no longer references {name}.')
        else:
            report.append(f'- Package {name}: {before[name]} → {after[name]}.')

    # The code the build compiles, changed since the pin.
    diff = git('diff', '--unified=0', pinned, target, '--', *compiled, cwd=game) if changed_game else ''
    changed = git('diff', '--name-only', pinned, target, cwd=game).splitlines() if changed_game else []
    waits = []
    file = None
    for line in diff.splitlines():
        if line.startswith('+++ '):
            file = line[6:] if line.startswith('+++ b/') else None
        elif line.startswith('+') and file and file.endswith('.cs') and '/Tests/' not in file and '.Tests/' not in file:
            code = line[1:].split('//', 1)[0]
            if re.search(r'\b(t|task)\.GetResultSafely\(\)', code):
                continue
            for pattern, name in blocking:
                if re.search(pattern, code):
                    waits.append(f'- `{file}`: {name}: `{line[1:].strip()[:160]}`')
                    break
    if waits:
        attention.append('New blocking waits in the game code. In the browser each of these blocks the page, so one that '
                         'waits on a web request or on work scheduled for the game thread never finishes and freezes the tab '
                         '(the browser smoke test catches the ones on its path). Waits on a task that has already finished, '
                         'as in a continuation, are fine:\n' + '\n'.join(waits[:40]))

    cited = mirrors(changed)
    if cited:
        lines = [f'- `{path}`: ' + ', '.join(f'`{f}`' for f in sorted(files)[:8]) + (f' and {len(files) - 8} more' if len(files) > 8 else '')
                 for path, files in sorted(cited.items())]
        attention.append('Game files the website mirrors changed. Where the website ports the game\'s logic by hand, '
                         'port the change too; the parity and wire-compat tests compare most of them with the game:\n' + '\n'.join(lines))
    if any(path.startswith('lyriclab/') for path in changed):
        automatic.append('The aligner (lyriclab/) changed; deploy rebuilds the aligner image from the new pin.')
    if any(path.startswith('build/framework/patches/') for path in changed):
        report.append('- The game\'s osu-framework patches changed (build/framework/patches). prepare.py applies them to the '
                      'browser\'s framework as well; the WebGL, Web Audio and threading code in src/Typebeat.Play/Framework is '
                      'worth a look against what they change.')
    if any(path.startswith('typebeat.Game/Online/') for path in changed):
        report.append('- The game\'s online code changed; the wire-compat tests check the site against its request and response models.')

    # Every browser patch against the new code.
    with tempfile.TemporaryDirectory() as temporary:
        failures_file = Path(temporary) / 'failures.json'
        check = subprocess.run([sys.executable, src / 'prepare.py', '--check', '--failures', failures_file], cwd=root,
                               capture_output=True, text=True)
        failures = json.loads(failures_file.read_text()) if failures_file.exists() else None
    if failures is None:
        attention.append('prepare.py stopped before checking the patches:\n```\n' + (check.stderr or check.stdout)[-3000:] + '\n```')
    elif failures:
        attention.append(f'{len(failures)} browser patches no longer apply, and the client does not build until they are redone '
                         'in src/Typebeat.Play/prepare.py:\n' + '\n'.join(f"- `{f['file']}`: {f['problem']}" for f in failures))

    lines = []
    lines += report
    if automatic:
        lines += ['', '### Done automatically', ''] + [f'- {item}' for item in automatic]
    lines += ['', '### Needs a person' if attention else '### Nothing needs a person', '']
    for item in attention:
        headline, *details = item.split('\n')
        lines.append(f'- {headline}')
        lines += [f'  {detail}' for detail in details]
    if not attention:
        lines.append('Every browser patch applies and nothing above needs checking by hand.')
    text = '\n'.join(lines) + '\n'
    print(text)
    if args.report:
        args.report.write_text(text)


main()
