"""Generate the browser build's source overlay. Neither upstream checkout is edited.

The overlay is the pinned client (external/typebeat-osu) and the pinned osu-framework, copied into
.local/play and changed only where a browser tab differs from a desktop: one thread, no native
libraries (BASS, SDL, Realm, SPIR-V), WebGL2 for OpenGL ES and Web Audio for BASS. Every change is an
exact-text patch that fails loudly if upstream moves, so a submodule bump cannot silently drift.
Every patch is tried before the build stops, so one run lists all the patches an upstream change broke.

upstream.json pins the osu-framework release (its commit and archive digest) and the payload digest of
the typebeat.Game.Resources version, both of which must be the ones the pinned game references;
src/Typebeat.Play/update.py moves them with the game. A game that ships a patched osu-framework
(build/framework in the game repo) references it at a version of its own: the release it was built from is
then the one in build/framework/framework-package.json, and its patches are applied here too.

    python3 src/Typebeat.Play/prepare.py            prepare the overlay and build the packs
    python3 src/Typebeat.Play/prepare.py --check    only apply the patches and report the ones that fail
"""
from pathlib import Path
import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile

# Windows opens text files in its own code page unless told otherwise; the game's sources are UTF-8.
if sys.platform == 'win32' and not sys.flags.utf8_mode:
    raise SystemExit(subprocess.run([sys.executable, '-X', 'utf8', *sys.argv]).returncode)

parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('--check', action='store_true', help='apply every patch, report the failures, and stop before building the packs')
parser.add_argument('--failures', type=Path, help='also write the failed patches to this file as JSON')
args = parser.parse_args()

src = Path(__file__).resolve().parent
root = src.parents[1]
build = root / '.local/play'
build.mkdir(parents=True, exist_ok=True)
upstream = root / 'external/typebeat-osu'
if not (upstream / 'typebeat.Game').is_dir():
    raise SystemExit('Run git submodule update --init external/typebeat-osu first')


def package_version(project, name):
    """The version a game project references a package at."""
    found = re.findall(rf'<PackageReference Include="{re.escape(name)}" Version="([^"]+)"', project.read_text())
    if len(found) != 1:
        raise SystemExit(f'Expected one {name} reference in {project}, found {len(found)}')
    return found[0]


game_project = upstream / 'typebeat.Game/typebeat.Game.csproj'
resources_version = package_version(game_project, 'typebeat.Game.Resources')
framework = json.loads((src / 'upstream.json').read_text())['osu-framework']
rev = framework['commit']
framework_reference = package_version(game_project, 'ppy.osu.Framework')
framework_release = framework_reference
framework_patches = []
# The game's patched osu-framework: the release it was built from, and the patches the browser needs as well.
framework_record = upstream / 'build/framework/framework-package.json'
if framework_record.exists():
    record = json.loads(framework_record.read_text())
    if record['version'] != framework_reference:
        raise SystemExit(f"The game references osu-framework {framework_reference} but its build/framework/framework-package.json "
                         f"records {record['version']}")
    framework_release = record['upstreamTag']
    if framework_release == framework['version'] and record['upstreamCommit'] != rev:
        raise SystemExit(f"The game's osu-framework is built from {framework_release} at {record['upstreamCommit']}, "
                         f"but src/Typebeat.Play/upstream.json pins that release at {rev}")
    framework_patches = sorted((upstream / 'build/framework/patches').glob('*.patch'))
if framework_release != framework['version']:
    raise SystemExit(f"The game's osu-framework is release {framework_release} but "
                     f"src/Typebeat.Play/upstream.json pins {framework['version']}: run python3 src/Typebeat.Play/update.py --sync")

archive = build / f'framework-{rev}.tar.gz'
if not archive.exists():
    subprocess.run(['curl', '-fLsS', f'https://codeload.github.com/ppy/osu-framework/tar.gz/{rev}', '-o', archive], check=True)
if hashlib.sha256(archive.read_bytes()).hexdigest() != framework['sha256']:
    raise SystemExit('Unexpected framework archive digest')

# Extracted under a fixed name, so the projects that reference it (the overlay, tools/PlayShaders)
# need no change when the pin moves.
fw_root = build / 'osu-framework'
fw = fw_root / 'osu.Framework'
if fw_root.exists():
    shutil.rmtree(fw_root)
with tarfile.open(archive) as tar:
    for f in tar:
        parts = f.name.split('/')
        if f.isfile() and len(parts) > 1 and parts[1] in ['osu.Framework', 'LICENCE', 'CodeAnalysis', 'Directory.Build.props', 'osu-framework.licenseheader', 'assets']:
            f.name = '/'.join(['osu-framework', *parts[1:]])
            tar.extract(f, build, filter='data')
# The game's framework patches, in file name order as the game applies them, before the browser's own. The
# archive's .cs files are CRLF and the patches LF. The ceiling stops git from finding this repository above:
# inside it, git apply skips every path outside the current folder and still succeeds, so a skip fails too.
for framework_patch in framework_patches:
    applied = subprocess.run(['git', 'apply', '--verbose', '--ignore-whitespace', framework_patch], cwd=fw_root, capture_output=True, text=True,
                             env={**os.environ, 'GIT_CEILING_DIRECTORIES': str(build.resolve()), 'LC_ALL': 'C'})
    if applied.returncode != 0 or 'Skipped patch' in applied.stdout + applied.stderr:
        raise SystemExit(f"The game's framework patch {framework_patch.name} does not apply to osu-framework {framework_release}:\n"
                         + applied.stderr)

# The browser build reports the pinned client's release version (YYYY.MDD.0 from its commit date), so
# the server sees the same API version as that desktop release and a version hash of its own.
commit, stamp = subprocess.run(['git', '-C', upstream, 'log', '-1', '--format=%H %cd', '--date=format-local:%Y %m %d'],
                               check=True, capture_output=True, text=True, env={'TZ': 'UTC', 'PATH': '/usr/bin:/bin:/usr/local/bin:/opt/homebrew/bin'}).stdout.split(' ', 1)
year, month, day = (int(x) for x in stamp.split())
version = f'{year}.{month}{day:02}.0'
(build / 'Version.props').write_text(f'''<Project>
  <PropertyGroup>
    <Version>{version}</Version>
    <InformationalVersion>{version}+{commit}</InformationalVersion>
    <IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>
  </PropertyGroup>
</Project>
''')

game = build / 'game'
for item in ('typebeat.Game', 'typebeat.Game.Rulesets.TypeBeat', 'Directory.Build.props', 'CodeAnalysis', 'FodyWeavers.xml', 'app.manifest', 'typebeat.licenseheader', 'assets', 'tools/upstream-sync/UPSTREAM'):
    target = game / item
    original = upstream / item
    if original.is_dir():
        if target.exists():
            shutil.rmtree(target)
        shutil.copytree(original, target, ignore=shutil.ignore_patterns('bin', 'obj'))
    elif original.is_file():
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(original, target)


failures = []
# What region() gives back for text it could not find: patches over it are skipped, as the failure
# that caused it is already recorded.
MISSING = '\0 missing region \0'


def fail(path, message):
    """Records a patch that no longer applies; the run stops once every patch has been tried."""
    shown = path.relative_to(build) if isinstance(path, Path) and path.is_relative_to(build) else path
    failures.append({'file': str(shown), 'problem': message})
    print(f'Upstream change in {shown}: {message}', file=sys.stderr)


def found(text, old):
    return f'expected one of {old[:200]!r}, found {text.count(old)}'


def text_of(path):
    """The file's text, or nothing (with the failure recorded) when upstream removed it."""
    if path.exists():
        return path.read_text()
    fail(path, 'the file no longer exists')
    return ''


def still_there(path):
    """For a file the game may delete as unused osu! code: whether it is still there to patch. When it is
    gone and no other file declares its type, the code the patch was for went with it and the patch is
    skipped; a type that moved to another file fails like any other upstream change."""
    if path.exists():
        return True
    declared = re.compile(rf'\b(class|record|struct|interface)\s+{re.escape(path.stem)}\b')
    moved = [f for f in game.rglob('*.cs') if declared.search(f.read_text(errors='ignore'))]
    if moved:
        fail(path, f'the file no longer exists, and {path.stem} is now declared in ' + ', '.join(str(f.relative_to(build)) for f in moved[:3]))
    else:
        print(f'Skipped the patch for {path.relative_to(build)}: the game removed it.')
    return False


def patch(path, old, new, count=1):
    if old == MISSING:
        return
    if not path.exists():
        return fail(path, 'the file no longer exists')
    text = path.read_text()
    if text.count(old) != count:
        return fail(path, f'expected {count} of {old[:200]!r}, found {text.count(old)}')
    path.write_text(text.replace(old, new))


def region(text, start, end, path='(region)'):
    """The text from start up to (not including) end, each found exactly once."""
    if text.count(start) != 1 or text.find(end, text.find(start)) < 0:
        fail(path, f'expected one {start[:200]!r} followed by {end[:120]!r}')
        return MISSING
    begin = text.index(start)
    stop = text.index(end, begin)
    return text[begin:stop]


def patch_region(path, start, end, replacements):
    """Exact-text replacements applied only between start and end (each old text once in that span)."""
    text = text_of(path)
    old = region(text, start, end, path)
    if old == MISSING:
        return
    new = old
    for a, b in replacements:
        if new.count(a) != 1:
            return fail(path, f'{found(new, a)} between {start[:120]!r} and {end[:120]!r}')
        new = new.replace(a, b)
    path.write_text(text.replace(old, new))


def copy_region(path, start, end, replacements, before):
    """Inserts a changed copy of the text between start and end ahead of before."""
    text = text_of(path)
    copy = region(text, start, end, path)
    if copy == MISSING:
        return
    for a, b in replacements:
        if copy.count(a) != 1:
            return fail(path, f'{found(copy, a)} between {start[:120]!r} and {end[:120]!r}')
        copy = copy.replace(a, b)
    if text.count(before) != 1:
        return fail(path, found(text, before))
    path.write_text(text.replace(before, copy + before))


browser = 'OperatingSystem.IsBrowser()'
browser_anywhere = 'System.' + browser  # some of these files do not import System

# ---------------------------------------------------------------------------------------------
# Framework
# ---------------------------------------------------------------------------------------------

# The browser host, window, WebGL2 binding and Web Audio components compile into the framework.
patch(fw / 'osu.Framework.csproj', '</Project>', '''  <ItemGroup Label="BrowserFiles">
    <Compile Include="../../../../src/Typebeat.Play/Framework/**/*.cs" />
  </ItemGroup>
</Project>''')

patch(fw / 'RuntimeInfo.cs', 'if (OS == 0)\n                throw', f'if ({browser}) OS = Platform.Browser;\n            if (OS == 0)\n                throw')
patch(fw / 'RuntimeInfo.cs', 'Android = 5\n', 'Android = 5, Browser = 6\n')

# Background work runs on the page's thread between frames: there are no other threads.
scheduler = fw / 'Threading/ThreadedTaskScheduler.cs'
patch(scheduler, 'threads = Enumerable.Range', f'threads = {browser} ? [] : Enumerable.Range')
patch(scheduler, 'tasks.Add(task);', f'if ({browser}) {{ ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task)); return; }}\n                tasks.Add(task);')
patch(scheduler, '=> threads.Length;', '=> Math.Max(1, threads.Length);')
patch(scheduler, '=> threads.Contains(Thread.CurrentThread) && TryExecuteTask(task);', f'=> ({browser} || threads.Contains(Thread.CurrentThread)) && TryExecuteTask(task);')

# Waiting on a task runs the queued work it depends on (see BrowserThreading).
tasks = fw / 'Extensions/TaskExtensions.cs'
patch(tasks, '#pragma warning disable RS0030\n            task.Wait();', f'if ({browser}) osu.Framework.Platform.Browser.BrowserThreading.RunUntilCompleted(task);\n\n#pragma warning disable RS0030\n            task.Wait();')
patch(tasks, '#pragma warning disable RS0030\n            return task.Result;', f'if ({browser}) osu.Framework.Platform.Browser.BrowserThreading.RunUntilCompleted(task);\n\n#pragma warning disable RS0030\n            return task.Result;')

# Frames are paced by requestAnimationFrame, never by sleeping.
patch(fw / 'Timing/ThrottledFrameClock.cs', 'if (Throttling && MaximumUpdateHz > 0', f'if (Throttling && !{browser} && MaximumUpdateHz > 0')

# Images decode through ImageSharp (managed) instead of the native stb_image.
patch(fw / 'Graphics/Textures/TextureUpload.cs', 'if (loadUsingStbi(', f'if (!{browser} && loadUsingStbi(')

# The browser runtime has no MD5; content hashes use a managed implementation.
extensions = fw / 'Extensions/ExtensionMethods.cs'
patch(extensions, 'Convert.ToHexStringLower(MD5.HashData(stream))', f'Convert.ToHexStringLower({browser} ? osu.Framework.Platform.Browser.Md5.HashData(stream) : MD5.HashData(stream))')
patch(extensions, 'Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(input)))', f'Convert.ToHexStringLower({browser} ? osu.Framework.Platform.Browser.Md5.HashData(Encoding.UTF8.GetBytes(input)) : MD5.HashData(Encoding.UTF8.GetBytes(input)))')
# Shaders are cross-compiled at build time (tools/PlayShaders); the browser has no SPIR-V compiler.
patch(fw / 'Graphics/Shaders/ShaderCompilationStore.cs', '            if (tryGetCached(filename, out VertexFragmentShaderCompilation? existing))',
      f'            if ({browser})\n                return osu.Framework.Platform.Browser.BrowserShaders.Get(filename);\n\n            if (tryGetCached(filename, out VertexFragmentShaderCompilation? existing))')
# Glyph caches are keyed by font name rather than by hashing every font file at startup.
patch(fw / 'IO/Stores/GlyphStore.cs', 'string hash = s.ComputeMD5Hash();', 'string hash = AssetName;')

# The OpenGL renderer runs unchanged, with its GL calls answered by WebGL2.
for file in sorted((fw / 'Graphics/OpenGL').rglob('*.cs')):
    text = file.read_text()
    if 'using osuTK.Graphics.ES30;' in text:
        file.write_text(text.replace('using osuTK.Graphics.ES30;', 'using osuTK.Graphics.ES30;\nusing GL = osu.Framework.Platform.Browser.WebGL;', 1))

# Mono WASM AOT's gsharedvt canonicalizer mismatches empty structs with explicit [StructLayout(Size=...)]
# against LLVM's ABI, causing RuntimeError: function signature mismatch when EqualityComparer<T> crosses
# AOT/interpreter boundaries. Give the padding structs explicit fields of the exact same size.
shaders_types = fw / 'Graphics/Shaders/Types'
patch(shaders_types / 'UniformPadding4.cs', '''    [StructLayout(LayoutKind.Sequential, Size = 4)]
    public record struct UniformPadding4;''', '''    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 4)]
    public record struct UniformPadding4
    {
        private readonly int pad;
        public bool Equals(UniformPadding4 other) => true;
        public override int GetHashCode() => 0;
    }''')
patch(shaders_types / 'UniformPadding8.cs', '''    [StructLayout(LayoutKind.Sequential, Size = 8)]
    public record struct UniformPadding8;''', '''    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 8)]
    public record struct UniformPadding8
    {
        private readonly long pad;
        public bool Equals(UniformPadding8 other) => true;
        public override int GetHashCode() => 0;
    }''')
patch(shaders_types / 'UniformPadding12.cs', '''    [StructLayout(LayoutKind.Sequential, Size = 12)]
    public record struct UniformPadding12;''', '''    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 12)]
    public record struct UniformPadding12
    {
        private readonly int pad0;
        private readonly int pad1;
        private readonly int pad2;
        public bool Equals(UniformPadding12 other) => true;
        public override int GetHashCode() => 0;
    }''')

# Avoid reallocating GPU uniform buffers on every update (use BufferSubData after initial allocation),
# compare unmanaged uniform structs by raw bytes (faster and avoids generic EqualityComparer gsharedvt calls),
# and skip unnecessary unbinding on WebGL2 where WebGL.cs tracks buffer state.
ubo = fw / 'Graphics/OpenGL/Buffers/GLUniformBuffer.cs'
patch(ubo, '        private int uboId;', '        private int uboId;\n        private bool initialised;')
patch(ubo, '''                if (value.Equals(data))
                    return;''', f'''                if ({browser}
                    ? MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)).SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref data, 1)))
                    : value.Equals(data))
                    return;''')
patch(ubo, '''            GL.BindBuffer(BufferTarget.UniformBuffer, uboId);
            GL.BufferData(BufferTarget.UniformBuffer, size, ref data, BufferUsageHint.DynamicDraw);
            GL.BindBuffer(BufferTarget.UniformBuffer, 0);''', f'''            GL.BindBuffer(BufferTarget.UniformBuffer, uboId);
            if ({browser} && initialised)
                GL.BufferSubData(BufferTarget.UniformBuffer, IntPtr.Zero, size, ref data);
            else
            {{
                GL.BufferData(BufferTarget.UniformBuffer, size, ref data, BufferUsageHint.DynamicDraw);
                initialised = true;
            }}
            if (!{browser})
                GL.BindBuffer(BufferTarget.UniformBuffer, 0);''')

# Audio: Web Audio components in place of BASS. Everything shares one thread, so audio work runs inline.
audio = fw / 'Audio'
patch(audio / 'AudioComponent.cs', 'protected bool CanPerformInline =>\n            ThreadSafety.IsAudioThread', f'protected bool CanPerformInline =>\n            {browser} || ThreadSafety.IsAudioThread')
manager = audio / 'AudioManager.cs'
patch(manager, '            syncAudioDevices();\n\n            // check for changes', f'            if ({browser}) return;\n\n            syncAudioDevices();\n\n            // check for changes')
patch(manager, 'var mixer = new BassAudioMixer(this, fallbackMixer, identifier);', f'AudioMixer mixer = {browser} ? new osu.Framework.Platform.Browser.WebAudioMixer(fallbackMixer, identifier) : new BassAudioMixer(this, fallbackMixer, identifier);')
patch(fw / 'Threading/AudioThread.cs', 'cpu_usage.Value = Bass.CPUUsage;', f'cpu_usage.Value = {browser} ? 0 : Bass.CPUUsage;')
patch(audio / 'Track/TrackStore.cs', 'TrackBass trackBass = new TrackBass(dataStream, name);', f'Track trackBass = {browser} ? new osu.Framework.Platform.Browser.TrackWebAudio(dataStream, name) : new TrackBass(dataStream, name);')
samples = audio / 'Sample/SampleStore.cs'
patch(samples, 'Dictionary<string, SampleBassFactory> factories = new Dictionary<string, SampleBassFactory>();', 'Dictionary<string, AudioCollectionManager<AdjustableAudioComponent>> factories = new Dictionary<string, AudioCollectionManager<AdjustableAudioComponent>>();')
patch(samples, 'out SampleBassFactory factory', 'out AudioCollectionManager<AdjustableAudioComponent> factory')
patch(samples, 'new SampleBassFactory(data, name, (BassAudioMixer)mixer) { PlaybackConcurrency = { Value = PlaybackConcurrency } };',
      f'{browser} ? new osu.Framework.Platform.Browser.SampleWebAudioFactory(data, name, mixer) : new SampleBassFactory(data, name, (BassAudioMixer)mixer) {{ PlaybackConcurrency = {{ Value = PlaybackConcurrency }} }};')
patch(samples, 'return factory?.CreateSample();', 'return factory is SampleBassFactory bass ? bass.CreateSample() : (factory as osu.Framework.Platform.Browser.SampleWebAudioFactory)?.CreateSample();')

# WebException's browser assembly is a stub that throws; see BrowserNet.
net = 'osu.Framework.Platform.Browser.BrowserNet'
request = fw / 'IO/Network/WebRequest.cs'
patch(request, 'new WebException(', f'{net}.WebException(', count=3)
patch(request, 'private static bool useIPv6 = Socket.OSSupportsIPv6;', f'private static bool useIPv6 = !{browser} && Socket.OSSupportsIPv6;')
# Requests go through the browser's fetch (HttpClientHandler), which decompresses and connects by itself.
patch(request, 'private static readonly HttpClient client = new HttpClient(\n            new SocketsHttpHandler', f'private static readonly HttpClient client = new HttpClient(\n            {browser} ? new HttpClientHandler() : new SocketsHttpHandler')
patch(request, 'wasTimeout = we.Status == WebExceptionStatus.Timeout;', f'wasTimeout = {net}.Status(we) == WebExceptionStatus.Timeout;')
# One thread cannot block on fetch: a synchronous Perform goes out as a synchronous XMLHttpRequest
# (see BrowserNet.Send). Everything the API client queues or performs asynchronously uses fetch.
patch(request, '        private async Task internalPerform(', '        private bool synchronous;\n\n        private async Task internalPerform(')
patch(request, '                Task.Factory.StartNew(() => PerformAsync().WaitSafely(), TaskCreationOptions.LongRunning).WaitSafely();',
      f'                if ({browser})\n                {{\n                    synchronous = true;\n                    PerformAsync().WaitSafely();\n                }}\n                else\n                    Task.Factory.StartNew(() => PerformAsync().WaitSafely(), TaskCreationOptions.LongRunning).WaitSafely();')
patch(request, '                        response = await client', f'                        response = synchronous ? {net}.Send(request) : await client')
# The browser sends its own User-Agent; the game's goes along as X-Typebeat-User-Agent (the server's
# registration route accepts either).
patch(request, '                    request.Headers.UserAgent.TryParseAdd(UserAgent);',
      f'                    request.Headers.UserAgent.TryParseAdd(UserAgent);\n                    if ({browser})\n                        request.Headers.TryAddWithoutValidation("X-Typebeat-User-Agent", UserAgent);')
# Response bodies stream as they arrive, so download progress moves (fetch otherwise buffers the whole body first).
patch(request, '                    reportForwardProgress();\n\n                    using (request)',
      f'                    if ({browser} && !synchronous)\n                        request.Options.Set(new HttpRequestOptionsKey<bool>("WebAssemblyEnableStreamingResponse"), true);\n\n                    reportForwardProgress();\n\n                    using (request)')

# ---------------------------------------------------------------------------------------------
# Client
# ---------------------------------------------------------------------------------------------

client = game / 'typebeat.Game'

csproj = client / 'typebeat.Game.csproj'
patch(csproj, f'<PackageReference Include="ppy.osu.Framework" Version="{framework_reference}"/>', '<ProjectReference Include="../../osu-framework/osu.Framework/osu.Framework.csproj"/>')
# Realm is native; the client's models are kept by a managed in-memory database with the same API.
patch(csproj, f'<PackageReference Include="Realm" Version="{package_version(csproj, "Realm")}"/>', '<ProjectReference Include="../../../../src/Typebeat.Realm/Realm.csproj"/>')
# The resources are read from the assembly the packs below are cut from.
resources_reference = '<Reference Include="typebeat.Game.Resources"><HintPath>../../assets/typebeat.Game.Resources.dll</HintPath></Reference>'
patch(csproj, f'<PackageReference Include="typebeat.Game.Resources" Version="{resources_version}"/>', resources_reference)

# Without Realm's weaver, lists are plain lists and backlinks are queries over the database.
for model in sorted(client.rglob('*.cs')):
    text = model.read_text()
    if 'RealmObject' not in text and 'EmbeddedObject' not in text:
        continue
    new = re.sub(r'(public IList<(\w+)> (\w+) \{ get; \}) = null!;', r'\1 = new List<\2>();', text)
    new = re.sub(r'(\[Backlink\(nameof\([\w.]+\)\)\]\s*\n\s*)public IQueryable<(\w+)> (\w+) \{ get; \} = null!;', r'\1public IQueryable<\2> \3 => GetBacklinks<\2>(nameof(\3));', new)
    if new != text:
        model.write_text(new)

# The resource assembly's payload is served from memory packs (see BrowserResources).
patch(client / 'OsuGameBase.cs', 'Resources.AddStore(new DllResourceStore(OsuResources.ResourceAssembly));',
      f'Resources.AddStore({browser} ? osu.Framework.Platform.Browser.BrowserResources.Game : new DllResourceStore(OsuResources.ResourceAssembly));')
# LocalCachedBeatmapMetadataSource is already disabled (Available => false); skip its native SQLite P/Invoke on browser
# so SQLitePCLRaw can be safely trimmed without invoking missing varargs native imports.
patch(client / 'Beatmaps/LocalCachedBeatmapMetadataSource.cs', '''                // required to initialise native SQLite libraries on some platforms.
                Batteries_V2.Init();
                raw.sqlite3_config(2 /*SQLITE_CONFIG_MULTITHREAD*/);''', f'''                if (!{browser})
                {{
                    // required to initialise native SQLite libraries on some platforms.
                    Batteries_V2.Init();
                    raw.sqlite3_config(2 /*SQLITE_CONFIG_MULTITHREAD*/);
                }}''')

# A map's own volume, which the game bakes into the song's samples through BASS, is applied by the page as the song plays.
# A game that opens the gained song on a pool thread (DeferredStream) gets the page's version ahead of it, and ahead of its
# check for an empty file: a song here is empty until it has arrived (LateSong), and must keep its volume all the same.
# GainedAudio reads what there is of the song when it is made, and the song is closed after it, as the game before that change
# did inside its using block. It also says that the volume was applied, as the game does where it opens the song.
scaled_store = client / 'Audio/ScaledAudioStore.cs'
if 'new DeferredStream(' in text_of(scaled_store):
    empty_check = "            // An empty file is the caller's cue to fall back, as a missing one is"
    patch(scaled_store, empty_check, f'''            if ({browser})
            {{
                using (source)
                {{
                    var gained = new osu.Framework.Platform.Browser.GainedAudio(source, gain);
                    osu.Framework.Logging.Logger.Log($@"Audio gain {{gain:0.##}}x applied to {{path}}.");
                    return gained;
                }}
            }}

{empty_check}''')
else:
    patch(scaled_store, 'return ScaledAudio.Open(source, gain);',
          f'return {browser} ? new osu.Framework.Platform.Browser.GainedAudio(source, gain) : ScaledAudio.Open(source, gain);')

api = client / 'Online/API/APIAccess.cs'
patch(api, 'new WebException(', f'{net}.WebException(', count=2)
patch(api, '(we.Response as HttpWebResponse)?.StatusCode', f'({net}.Response(we) as HttpWebResponse)?.StatusCode')
patch(api, '(we.Status == WebExceptionStatus.UnknownError', f'({net}.Status(we) == WebExceptionStatus.UnknownError')
patch(client / 'Online/Notifications/WebSocket/WebSocketNotificationsClient.cs', 'throw new WebException(', f'throw {net}.WebException(')
# The installed game moves to a second address after a request that never arrived, for the rest of its run. A page
# may only ask the site it came from, so there every later request would fail, scores included, until a reload.
patch(api, 'new ApiHostSelector(endpoints.APIUrl))', f'new ApiHostSelector(endpoints.APIUrl, {browser} ? null : new ApiHostSelector(endpoints.APIUrl).FallbackApiRoot))')
# Browsers set no proxy and no WebSocket headers. The hubs' SignalR client already sends the token as the
# access_token query on a browser; the notification socket does the same (the server accepts either).
patch(client / 'Online/HubClientConnector.cs', 'if (RuntimeInfo.OS != RuntimeInfo.Platform.iOS)', f'if (RuntimeInfo.OS != RuntimeInfo.Platform.iOS && !{browser})')
patch(client / 'Online/Notifications/WebSocket/WebSocketNotificationsClientConnector.cs', '''            socket.Options.SetRequestHeader(@"Authorization", @$"Bearer {api.AccessToken}");
            socket.Options.Proxy = WebRequest.DefaultWebProxy;
            socket.Options.Proxy?.Credentials = CredentialCache.DefaultCredentials;''', f'''            if ({browser})
                endpoint += (endpoint.Contains('?') ? "&" : "?") + "access_token=" + Uri.EscapeDataString(api.AccessToken ?? string.Empty);
            else
            {{
                socket.Options.SetRequestHeader(@"Authorization", @$"Bearer {{api.AccessToken}}");
                socket.Options.Proxy = WebRequest.DefaultWebProxy;
                socket.Options.Proxy?.Credentials = CredentialCache.DefaultCredentials;
            }}''')
# Gameplay waits for the score token, which on desktop the load thread blocks for. A blocked page
# cannot run the request it waits on, so the token is fetched asynchronously during loading and the
# loader holds the player back until it has arrived (or failed), keeping the desktop order.
submitting = client / 'Screens/Play/SubmittingPlayer.cs'
patch(submitting, '''        protected override void LoadAsyncComplete()
        {
            base.LoadAsyncComplete();
            handleTokenRetrieval();
        }

        private bool handleTokenRetrieval()''', '''        /// <summary>
        /// The score token request, which has finished once gameplay may start.
        /// </summary>
        public Task TokenRetrieval { get; private set; } = Task.CompletedTask;

        protected override void LoadAsyncComplete()
        {
            base.LoadAsyncComplete();
            TokenRetrieval = handleTokenRetrieval();
        }

        private async Task<bool> handleTokenRetrieval()''')
patch(submitting, 'var failure = runTokenRequest(req);', 'var failure = await runTokenRequest(req);')
patch(submitting, 'failure = runTokenRequest(retry);', 'failure = await runTokenRequest(retry);')
if 'Thread.Sleep(wait);' in text_of(submitting):  # the game waits a moment before it asks again for a lost token
    patch(submitting, 'Thread.Sleep(wait);', 'await Task.Delay(wait).ConfigureAwait(false);')
patch(submitting, 'private Exception runTokenRequest(APIRequest<APIScoreToken> req)', 'private async Task<Exception> runTokenRequest(APIRequest<APIScoreToken> req)')
patch(submitting, 'if (!tcs.Task.Wait(30000))', 'if (await Task.WhenAny(tcs.Task, Task.Delay(30000)).ConfigureAwait(false) != tcs.Task)')
patch(submitting, '            return tcs.Task.GetResultSafely();\n        }', '            return await tcs.Task.ConfigureAwait(false);\n        }')
patch(client / 'Screens/Play/PlayerLoader.cs', '''                // don't push unless the player is ready to start gameplay
                && ReadyForGameplay;''', '''                // don't push unless the player is ready to start gameplay
                && ReadyForGameplay
                // nor before its score token has arrived (see SubmittingPlayer.TokenRetrieval)
                && (CurrentPlayer as SubmittingPlayer)?.TokenRetrieval.IsCompleted != false;''')
# A play that is behind the song catches up in steps, for 10 ms at a time. The desktop comes back for more at
# once; the page does only with its next frame, which on a slow computer let the lyrics fall further and
# further behind.
patch(client / 'Rulesets/UI/FrameStabilityContainer.cs', 'private const double max_catchup_milliseconds = 10;',
      f'private static readonly double max_catchup_milliseconds = {browser} ? 100 : 10;')

# Song select can open before the library has been read, which one thread cannot wait for: it starts out
# empty instead, and fills as the library does.
patch(client / 'Database/RealmDetachedBeatmapStore.cs', '            loaded.Wait(cancellationToken ?? CancellationToken.None);',
      f'            if (!{browser})\n                loaded.Wait(cancellationToken ?? CancellationToken.None);')

# Images from a loopback dev server: fetched without blocking where the caller can wait asynchronously,
# and as a synchronous request where it cannot (see BrowserNet.Send).
loopback = client / 'Online/LoopbackAwareStore.cs'
patch(loopback, '            return Task.Run(() => fetch(url, cancellationToken)!, cancellationToken);',
      f'            if ({browser})\n                return fetchAsync(url, cancellationToken)!;\n\n            return Task.Run(() => fetch(url, cancellationToken)!, cancellationToken);')
patch(loopback, '                request.PerformAsync(cancellationToken).GetAwaiter().GetResult();',
      f'                if ({browser})\n                    request.Perform();\n                else\n                    request.PerformAsync(cancellationToken).GetAwaiter().GetResult();')
patch(loopback, '        private static byte[]? fetch(string url, CancellationToken cancellationToken)', '''        private static async Task<byte[]?> fetchAsync(string url, CancellationToken cancellationToken)
        {
            try
            {
                using var request = new WebRequest(url) { AllowInsecureRequests = true };
                await request.PerformAsync(cancellationToken).ConfigureAwait(false);
                return request.GetResponseData();
            }
            catch (Exception e)
            {
                Logger.Log($@"Failed to fetch {url} from the local dev server: {e.Message}", LoggingTarget.Network, LogLevel.Verbose);
                return null;
            }
        }

        private static byte[]? fetch(string url, CancellationToken cancellationToken)''')
patch(client / 'Utils/SentryLogger.cs', 'return we.Status == WebExceptionStatus.Timeout;', f'return {net}.Status(we) == WebExceptionStatus.Timeout;')

# The API client runs its request loop on a thread that blocks on each request. In the browser the
# same loop runs as an async loop between frames, awaiting each request instead of blocking on it.
apireq = client / 'Online/API/APIRequest.cs'
copy_region(apireq, '        public void Perform()\n        {\n            if (API == null)', '        /// <summary>\n        /// Perform any post-processing actions after a successful request.',
            [('public void Perform()', 'public async System.Threading.Tasks.Task PerformAsync()'),
             ('WebRequest.Perform();', 'await WebRequest.PerformAsync().ConfigureAwait(false);')],
            '        /// <summary>\n        /// Perform any post-processing actions after a successful request.')

# Whoever is signed in on the website is signed in in the game, with a token the page hands over
# (Game/BrowserSession.cs). The loop below takes the page's answers between requests, so that no answer
# reaches another player than the one who asked, and has the page fetch a new token as the old one runs
# out. The token is not stored with the settings, and the site's own pages take the login form's place.
shutil.copy2(src / 'Game/BrowserSession.cs', client / 'Online/API')
patch(api, '''            authentication.TokenString = config.Get<string>(OsuSetting.Token);
            authentication.Token.ValueChanged += onTokenChanged;''', '            applySession();')
patch(api, '        private void onTokenChanged(ValueChangedEvent<OAuthToken> e) => config.SetValue(OsuSetting.Token, config.Get<bool>(OsuSetting.SavePassword) ? authentication.TokenString : string.Empty);',
      '''        /// <summary>
        /// Signs in or out as the website's latest answer says, if there is a new one. Another token for the
        /// player who is signed in already only takes the old one's place.
        /// </summary>
        private void applySession()
        {
            if (BrowserSession.Take() is not BrowserSession session)
                return;

            var current = authentication.Token.Value as BrowserSession;

            if (current != null && session.SignedIn && current.UserId == session.UserId)
            {
                authentication.Token.Value = session;
                return;
            }

            if (current != null)
                Logout();

            if (!session.SignedIn)
                return;

            ProvidedUsername = session.Username;
            authentication.Token.Value = session;
            state.Value = APIState.Connecting;
        }

        /// <summary>
        /// The access token, a new one first when the current one is about to expire.
        /// </summary>
        private async Task<string> requestAccessToken()
        {
            if (authentication.Token.Value?.IsValid == false)
            {
                await BrowserSession.Renew();
                applySession();
            }

            return authentication.Token.Value?.IsValid == true ? authentication.Token.Value.AccessToken : null;
        }''')
# Elsewhere the current token is used until it actually expires; the loop replaces it 30 seconds ahead.
patch(client / 'Online/API/OAuth.cs', '            // if we already have a valid access token, let\'s use it.\n            if (accessTokenValid) return true;',
      f'            // if we already have a valid access token, let\'s use it.\n            if (accessTokenValid) return true;\n\n            if ({browser})\n                return !string.IsNullOrEmpty(Token.Value?.AccessToken) && Token.Value.ExpiresIn > 0;')
login = client / 'Overlays/Login'
shutil.copy2(src / 'Game/BrowserLoginForm.cs', login)
patch(login / 'LoginPanel.cs', '''                    Child = form = new LoginForm
                    {
                        RequestHide = RequestHide
                    };''', '                    Child = new BrowserLoginForm();')
patch(login / 'LoginPanel.cs', 'api.Logout', 'BrowserSession.SignOut', 2)

patch(api, '            var thread = new Thread(run)', '            var thread = new Thread(() => run().GetAwaiter().GetResult())')
patch(api, '            thread.Start();\n        }',
      f'            if ({browser})\n                Task.Run(run).ContinueWith(t => Logger.Error(t.Exception, "The API loop stopped."), TaskContinuationOptions.OnlyOnFaulted);\n            else\n                thread.Start();\n        }}')
patch_region(api, '        private void run()', '        /// <summary>\n        /// Query the liveness probe', [
    ('private void run()', 'private async Task run()'),
    ('            while (!cancellationToken.IsCancellationRequested)\n            {\n', '            while (!cancellationToken.IsCancellationRequested)\n            {\n                applySession();\n\n'),
    ('Thread.Sleep(5000);', 'await Task.Delay(5000);'),
    ('if (!probeLiveness(out _))', 'if (!(await probeLiveness()).Alive)'),
    ('processQueuedRequests(anonymousOnly: true);\n\n                    Thread.Sleep(50);', 'await processQueuedRequests(anonymousOnly: true);\n\n                    await Task.Delay(50);'),
    ('                    attemptConnect();\n\n                    if (state.Value != APIState.Online)\n                    {\n                        Thread.Sleep(50);',
     '                    await attemptConnect();\n\n                    if (state.Value != APIState.Online)\n                    {\n                        await Task.Delay(50);'),
    ('if (authentication.RequestAccessToken() == null)', 'if (await requestAccessToken() == null)'),
    ('bool alive = probeLiveness(out string reason);', 'var (alive, reason) = await probeLiveness();'),
    ('                processQueuedRequests();\n                Thread.Sleep(50);', '                await processQueuedRequests();\n                await Task.Delay(50);'),
])
patch_region(api, '        private bool probeLiveness([CanBeNull] out string reason)', '        private void triggerOutage(string reason)', [
    ('private bool probeLiveness([CanBeNull] out string reason)', 'private async Task<(bool Alive, string Reason)> probeLiveness()'),
    ('            if (Endpoints.LivenessProbeUrl == null)\n            {\n                reason = null;\n                return true;', '            if (Endpoints.LivenessProbeUrl == null)\n            {\n                return (true, null);'),
    ('req.Perform();', 'await req.PerformAsync();'),
    ('                Logger.Log($"Liveness probe failed: {ex}", LoggingTarget.Network);\n                reason = null;\n                return true;', '                Logger.Log($"Liveness probe failed: {ex}", LoggingTarget.Network);\n                return (true, null);'),
    ('            if (req.Aborted || req.ResponseObject == null)\n            {\n                reason = null;\n                return true;', '            if (req.Aborted || req.ResponseObject == null)\n            {\n                return (true, null);'),
    ('            reason = req.ResponseObject.Reason;\n            return req.ResponseObject.Status != LivenessProbeResponse.LivenessStatus.Down;',
     '            return (req.ResponseObject.Status != LivenessProbeResponse.LivenessStatus.Down, req.ResponseObject.Reason);'),
])
patch_region(api, '        private void processQueuedRequests(bool anonymousOnly = false)', '        /// <summary>\n        /// From a non-connected state', [
    ('private void processQueuedRequests(', 'private async Task processQueuedRequests('),
    ('                handleRequest(req, sentAnonymously: anonymousOnly);', '                await handleRequest(req, sentAnonymously: anonymousOnly);'),
])
patch(api, region(text_of(api), '            if (!authentication.HasValidAccessToken)', '            switch (state.Value)', api), '''            if (await requestAccessToken() == null)
            {
                Logout();
                return;
            }

''')
patch_region(api, '        private void attemptConnect()', '        public void Perform(APIRequest request)', [
    ('private void attemptConnect()', 'private async Task attemptConnect()'),
    ('!probeLiveness(out string reason))', 'await probeLiveness() is (false, var reason))'),
    ('if (!handleRequest(verificationRequest))', 'if (!await handleRequest(verificationRequest))'),
    ('if (!handleRequest(userReq))', 'if (!await handleRequest(userReq))'),
    ('Thread.Sleep(500);', 'await Task.Delay(500);'),
])
patch(api, '''        public Task PerformAsync(APIRequest request) =>
            Task.Factory.StartNew(() => Perform(request), TaskCreationOptions.LongRunning);''', '''        public async Task PerformAsync(APIRequest request)
        {
            try
            {
                request.AttachAPI(this);
                await request.PerformAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // todo: fix exception handling
                request.Fail(e);
            }
        }''')
patch_region(api, '        private bool handleRequest(APIRequest req, bool sentAnonymously = false)', '        private readonly Bindable<APIState> state', [
    ('private bool handleRequest(', 'private async Task<bool> handleRequest('),
    ('req.Perform();', 'await req.PerformAsync();'),
])

# A dismissed wizard counts as seen on the web. It remains available from Settings.
patch(client / 'Overlays/FirstRunSetupOverlay.cs', '                base.Show();', '''                base.Show();
                showFirstRunSetup.Value = false;''')

# Every song of the site is there as if it were installed, with no download and no import. Its record comes from the
# site's list, what it consists of when somebody lands on it, and its files as they are needed (Game/BrowserLibrary.cs,
# Framework/Browser/BrowserLateFiles.cs).
select = client / 'Screens/Select'
play = client / 'Screens/Play'
for name in ('BrowserLibrary.cs', 'BrowserSongRequest.cs', 'BrowserPictures.cs'):
    shutil.copy2(src / 'Game' / name, select)
shutil.copy2(src / 'Game/BrowserLibraryStore.cs', client / 'Database')
shutil.copy2(src / 'Game/BrowserPlayerLoader.cs', play)
library = 'Screens.Select.BrowserLibrary'
late_files = 'osu.Framework.Platform.Browser.BrowserLateFiles'

# They stand beside the stored songs in the list song select is made from.
detached = client / 'Database/RealmDetachedBeatmapStore.cs'
patch(detached, '''            lock (detachedBeatmapSets)
                return detachedBeatmapSets.GetBoundCopy();''', '''            mergeLibrary();
            return shownBeatmapSets.GetBoundCopy();''')
patch(detached, '            realmSubscription = realm.RegisterForNotifications(', '''            followLibrary();
            realmSubscription = realm.RegisterForNotifications(''')
patch(detached, "            // We can't start processing operations until we have finished detaching the initial list.", '''            mergeLibrary();

            // We can't start processing operations until we have finished detaching the initial list.''')

# A song is got ready before it is selected or started. Meanwhile it is the one that a press of enter means, and
# nothing else is selected in its place.
for song in (select / 'Legacy/SongSelect.cs', select / 'SongSelect.cs'):
    patch(song, '        private BeatmapInfo? debounceQueuedSelection;', '''        private protected readonly BrowserSongRequest request = new BrowserSongRequest();

        private BeatmapInfo? debounceQueuedSelection;''')
    patch(song, '                if (Beatmap.Value.BeatmapInfo.Equals(debounceQueuedSelection))', '''                var picked = debounceQueuedSelection;

                if (request.Wait(this, picked, () =>
                    {
                        debounceQueuedSelection = picked;
                        performDebounceSelection();
                    }))
                    return;

                if (Beatmap.Value.BeatmapInfo.Equals(debounceQueuedSelection))''')
    patch(song, '            // To ensure sanity, cancel any pending selection', '''            if (request.Wait(this, beatmap, () => SelectAndRun(beatmap, startAction), GetContainingInputManager()?.CurrentState?.Keyboard.ControlPressed == true))
            {
                cancelDebounceSelection();
                return;
            }

            // To ensure sanity, cancel any pending selection''')
    patch(song, '            carousel.CurrentGroupedBeatmap = groupedBeatmap;', '''            if (request.Map?.Equals(groupedBeatmap.Beatmap) == false)
                request.Forget();

            carousel.CurrentGroupedBeatmap = groupedBeatmap;''')
    patch(song, '            // While filtering, let', '''            if (request.Map != null)
                return false;

            // While filtering, let''')
    patch(song, '        private void onLeavingScreen()\n        {', '''        private void onLeavingScreen()
        {
            request.Forget();''')
    patch(song, 'SelectAndRun(Beatmap.Value.BeatmapInfo, OnStart);', 'SelectAndRun(request.Map ?? Beatmap.Value.BeatmapInfo, OnStart);',
          count=max(1, text_of(song).count('SelectAndRun(Beatmap.Value.BeatmapInfo, OnStart);')))
    patch(song, '            cancelDebounceSelection();\n\n            var beatmapInfo = workingBeatmap.BeatmapInfo;', '''            cancelDebounceSelection();
            request.Forget();

            var beatmapInfo = workingBeatmap.BeatmapInfo;''')
    # A song of the site's is always there. A stored copy can be deleted, and the site's takes its place.
    patch(song, '        public void Delete(BeatmapSetInfo beatmapSet) => dialogOverlay?.Push(new BeatmapDeleteDialog(beatmapSet));', '''        public void Delete(BeatmapSetInfo beatmapSet)
        {
            if (BrowserLibrary.IsLibrary(beatmapSet.ID))
                Overlays.BrowserUnavailable.Notify();
            else
                dialogOverlay?.Push(new BeatmapDeleteDialog(beatmapSet));
        }''')

# Ctrl is let go of by the time a song that was not there starts on autoplay.
for path in (select / 'Legacy/SoloSongSelect.cs', select / 'SoloSongSelect.cs'):
    patch(path, 'if (GetContainingInputManager()?.CurrentState?.Keyboard.ControlPressed == true)',
          'if (request.HeldControl || GetContainingInputManager()?.CurrentState?.Keyboard.ControlPressed == true)')

# A set which changes is replaced in the list, and the current map read from the database again. Most have no row there.
carousel = select / 'BeatmapCarousel.cs'
for path in (select / 'Legacy/BeatmapCarousel.cs', carousel):
    patch(path, 'var refreshedNewBeatmap = realm.Run(r => r.FindWithRefresh<BeatmapInfo>(id)?.Detach());',
          'var refreshedNewBeatmap = BrowserLibrary.IsLibrary(id) ? matchingNewBeatmap : realm.Run(r => r.FindWithRefresh<BeatmapInfo>(id)?.Detach());')
for folder in ('', 'Legacy/'):
    patch(select / f'{folder}FooterButtonOptions.cs', 'realm.Run(r => r.Find<BeatmapInfo>(workingBeatmap.Value.BeatmapInfo.ID)?.ToLive(realm));',
          'realm.Run(r => BrowserLibrary.Recall(r, workingBeatmap.Value.BeatmapInfo)?.ToLive(realm));')
    patch(select / f'{folder}BeatmapMetadataWedge.cs', 'r.Find<BeatmapInfo>(beatmap.Value.BeatmapInfo.ID);', 'BrowserLibrary.Recall(r, beatmap.Value.BeatmapInfo);')
    patch(select / f'{folder}BeatmapTitleWedge.cs', 'r.Find<BeatmapInfo>(working.Value.BeatmapInfo.ID);', 'BrowserLibrary.Recall(r, working.Value.BeatmapInfo);')
patch(select / 'HandWedgeOptions.cs', 'realm.Run(r => r.Find<BeatmapInfo>(workingBeatmap.Value.BeatmapInfo.ID)?.ToLive(realm));',
      'realm.Run(r => BrowserLibrary.Recall(r, workingBeatmap.Value.BeatmapInfo)?.ToLive(realm));')

# Small pictures are the covers the site made, so that a card on display fetches nothing of its song. The large picture
# of a song takes its place when it has arrived (Game/BrowserPictures.cs).
for folder in ('', 'Legacy/'):
    patch(select / f'{folder}PanelSetBackground.cs', '                if (working == null && value == null)', '''                clearCover();

                if (working == null && value == null)''')
patch(select / 'PanelSetBackground.cs', '        private void loadContentIfRequired()\n        {', '''        private void loadContentIfRequired()
        {
            loadCover();
''')
patch(select / 'PanelSetBackground.cs', '            Beatmap = other.Beatmap;', '''            if (other.coverAddress != null)
            {
                showCover(other.coverAddress);
                return;
            }

            Beatmap = other.Beatmap;''')
for card, picture, shown in (('HandCardMapset', 'setBackground', 's.Beatmaps.MinBy(b => b.OnlineID)'),
                             ('HandCardStandalone', 'beatmapBackground', 'b'),
                             ('HandCardDifficulty', 'background', 'b'),
                             ('HandDifficultyTab', 'background', 'Beatmap'),
                             ('HandSleeveBack', 'Picture', 's.Beatmaps.MinBy(b => b.OnlineID)'),
                             ('Legacy/PanelBeatmapSet', 'setBackground', 's.Beatmaps.MinBy(b => b.OnlineID)'),
                             ('Legacy/PanelBeatmapStandalone', 'beatmapBackground', 'b')):
    patch(select / f'{card}.cs', f'{picture}.Beatmap = beatmaps.GetWorkingBeatmap({shown})', f'{picture}.ShowCard({shown}!, beatmaps)')
patch(client / 'Beatmaps/Drawables/UpdateableBeatmapBackgroundSprite.cs', '            if (model is BeatmapInfo localModel)',
      '''            if (model is BeatmapInfo map && BrowserCover.StandsInFor(map))
                return BrowserCover.CreateFor(map);

            if (model is BeatmapInfo localModel)''')
background = client / 'Screens/Backgrounds/BackgroundScreenBeatmap.cs'
patch(background, '''                    cancellationSource?.Cancel();
                    LoadComponentAsync(new BeatmapBackground(beatmap), switchBackground,''', '''                    cancellationSource?.Cancel();

                    if (waitForPicture())
                        return;

                    LoadComponentAsync(new BeatmapBackground(beatmap), switchBackground,''')
patch(background, '            switchBackground(background);', '''            switchBackground(background);
            waitForPicture();''')
patch(client / 'Overlays/NowPlayingOverlay.cs', '                sprite.Texture = beatmap.GetBackground() ?? textures.Get(@"Backgrounds/bg2");',
      f'''                sprite.Texture = beatmap.GetBackground() ?? textures.Get(@"Backgrounds/bg2");
                {library}.AwaitPicture(beatmap, () => Schedule(() =>
                {{
                    sprite.Texture = beatmap.GetBackground() ?? sprite.Texture;
                    ForceRedraw();
                }}));''')
patch(fw / 'Graphics/Textures/TextureUpload.cs', '            return Image.Load<TPixel>(DECODER_OPTIONS, stream);',
      '''            if (stream is osu.Framework.Platform.Browser.LatePicture picture)
                return picture.Load<TPixel>();

            return Image.Load<TPixel>(DECODER_OPTIONS, stream);''')

# The loading screen waits for the song (Game/BrowserPlayerLoader.cs). A play has something to remember, so the map gets
# its row there.
loader = play / 'PlayerLoader.cs'
patch(loader, '            CurrentPlayer = createPlayer();', '''            if (waitForSong())
                return;

            CurrentPlayer = createPlayer();''')
patch(loader, '            muteWarningShownOnce = sessionStatics.GetBindable<bool>(', f'''            {library}.Install(Beatmap.Value.BeatmapInfo);

            muteWarningShownOnce = sessionStatics.GetBindable<bool>(''')
patch(play / 'PlayerSettings/BeatmapOffsetControl.cs', 'b.AudioEquals(beatmap.Value.BeatmapInfo)', f'{library}.SharesSong(b, beatmap.Value.BeatmapInfo)')
display = play / 'BeatmapMetadataDisplay.cs'
patch(display, '''                                new Sprite
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Texture = beatmap.GetBackground(),
                                    Origin = Anchor.Centre,
                                    Anchor = Anchor.Centre,
                                    FillMode = FillMode.Fill,
                                },''', '''                                createPicture(),''')
solo = select / 'SoloSongSelect.cs'

# Whoever looks a map up finds the site's too, and what the player does to one gives it a row. A set can then have two
# rows: that one, and the one of a copy the player put here, which goes first.
manager = client / 'Beatmaps/BeatmapManager.cs'
patch(manager, '''                if (refetch)
                    workingBeatmapCache.Invalidate(beatmapInfo);''', f'''                if ({library}.Current(beatmapInfo) is BeatmapInfo current)
                    return workingBeatmapCache.GetWorkingBeatmap(current);

                if (refetch)
                    workingBeatmapCache.Invalidate(beatmapInfo);''')
patch(manager, '        public bool IsAvailableLocally(IBeatmapInfo model)\n        {', f'''        public bool IsAvailableLocally(IBeatmapInfo model)
        {{
            if ({library}.Find(model.OnlineID) != null)
                return true;
''')
patch(manager, '            return Realm.Run(r => r.All<BeatmapSetInfo>().FirstOrDefault(query)?.ToLive(Realm));',
      f'            return {library}.Find(Realm.Run(r => r.All<BeatmapSetInfo>().Where(query).AsEnumerable().MinBy(s => {library}.IsReplaced(s))?.ToLive(Realm)), query);')
patch(manager, '''        public BeatmapInfo? QueryBeatmap(Expression<Func<BeatmapInfo, bool>> query) => Realm.Run(r =>
            r.All<BeatmapInfo>().Filter($@"{nameof(BeatmapInfo.BeatmapSet)}.{nameof(BeatmapSetInfo.DeletePending)} == false").FirstOrDefault(query)?.Detach());''',
      f'''        public BeatmapInfo? QueryBeatmap(Expression<Func<BeatmapInfo, bool>> query) => {library}.Find(Realm.Run(r =>
            r.All<BeatmapInfo>().Filter($@"{{nameof(BeatmapInfo.BeatmapSet)}}.{{nameof(BeatmapSetInfo.DeletePending)}} == false")
             .Where(query).AsEnumerable().MinBy(b => {library}.IsReplaced(b.BeatmapSet))?.Detach()), query);''')
patch(manager, '''        public BeatmapInfo? QueryOnlineBeatmapId(int id) => Realm.Run(r =>
            r.All<BeatmapInfo>()
             .ForOnlineId(id)
             // See https://github.com/ppy/osu/issues/36234 for why this isn't a SingleOrDefault().
             .FirstOrDefault()
             ?.Detach()
        );''', f'''        public BeatmapInfo? QueryOnlineBeatmapId(int id) => {library}.FindReady(Realm.Run(r =>
            r.All<BeatmapInfo>()
             .ForOnlineId(id)
             .AsEnumerable()
             .MinBy(b => {library}.IsReplaced(b.BeatmapSet))
             ?.Detach()
        ), id);''')
for change in ('bool Hide(BeatmapInfo beatmapInfo)', 'void Restore(BeatmapInfo beatmapInfo)'):
    patch(manager, f'        public {change}\n        {{', f'''        public {change}
        {{
            {library}.Install(beatmapInfo);
''')
patch(manager, '        public void Restore(BeatmapSetInfo beatmapSetInfo)\n        {', f'''        public void Restore(BeatmapSetInfo beatmapSetInfo)
        {{
            {library}.Install(beatmapSetInfo.Beatmaps.FirstOrDefault());
''')
patch(manager, '''                beatmapInfo = r.Find<BeatmapInfo>(beatmapInfo.ID)!;

            return beatmapInfo.BeatmapSet!''', '''                beatmapInfo = r.Find<BeatmapInfo>(beatmapInfo.ID) ?? beatmapInfo;

            return beatmapInfo.BeatmapSet!''')
for change in ('MarkPlayed', 'MarkNotPlayed'):
    patch(manager, f'        public void {change}(BeatmapInfo beatmapSetInfo) => Realm.Run(r =>\n        {{', f'''        public void {change}(BeatmapInfo beatmapSetInfo) => Realm.Run(r =>
        {{
            {library}.Install(beatmapSetInfo);
''')
patch(manager, '        public void SetIntroPoolInclusion(BeatmapSetInfo beatmapSetInfo, bool? inclusion) => Realm.Run(r =>\n        {',
      f'''        public void SetIntroPoolInclusion(BeatmapSetInfo beatmapSetInfo, bool? inclusion) => Realm.Run(r =>
        {{
            {library}.Install(beatmapSetInfo.Beatmaps.FirstOrDefault());
''')
patch(client / 'Scoring/ScoreImporter.cs', '                model.BeatmapInfo = realm.Find<BeatmapInfo>(model.BeatmapInfo.ID)!;', f'''            {{
                {library}.Install(model.BeatmapInfo);
                model.BeatmapInfo = realm.Find<BeatmapInfo>(model.BeatmapInfo.ID)!;
            }}''')
patch(client / 'Scoring/ScoreManager.cs', '                var beatmapScores = r.Find<BeatmapInfo>(beatmap.ID)!.Scores.ToList();', f'''                {library}.Install(beatmap);
                var beatmapScores = r.Find<BeatmapInfo>(beatmap.ID)!.Scores.ToList();''')

# Its files are read from memory, where the page put them. Until its picture is there a map has none: what the game
# finds now it keeps. Going through a set's charts is only for a video they share, and none is played.
working_maps = client / 'Beatmaps/WorkingBeatmapCache.cs'
patch(client / 'Database/RealmFileStore.cs', '            Store = new StorageBackedResourceStore(Storage);',
      f'            Store = {late_files}.Over(new StorageBackedResourceStore(Storage), Storage.Exists);')
patch(client / 'Database/RealmFileStore.cs', '                        Storage.Delete(file.GetStoragePath());',
      '''                        Storage.Delete(file.GetStoragePath());
                        osu.Framework.Platform.Browser.BrowserStorage.Forget(Storage.GetFullPath(file.GetStoragePath()));''')
patch(working_maps, '                    return new Beatmap { BeatmapInfo = BeatmapInfo };', f'''                    return new Beatmap {{ BeatmapInfo = BeatmapInfo }};

                if ({library}.TakeChart(BeatmapInfo) is IBeatmap chart)
                    return chart;''')
patch(working_maps, '                    var texture = store.Get(fileStorePath);', f'''
                    if ({late_files}.IsMissing(fileStorePath))
                        return null;

                    var texture = store.Get(fileStorePath);''')
patch(working_maps, '                foreach (var difficulty in BeatmapSetInfo.Beatmaps)', f'''                if ({browser_anywhere})
                    return storyboard;

                foreach (var difficulty in BeatmapSetInfo.Beatmaps)''')
# How long a song is, is only known once it is here. The chart says it well enough to start from the right place.
# A game that applies the restart point once the track has loaded (ApplyPreviewRestartPoint) takes the chart's length the
# same way, passed in by both of its callers, since a song here can still report no length then.
working_beatmap = client / 'Beatmaps/WorkingBeatmap.cs'
if 'ApplyPreviewRestartPoint(' in text_of(working_beatmap):
    patch(working_beatmap, 'internal static void ApplyPreviewRestartPoint(Track target, int previewTime, double offset)',
          'internal static void ApplyPreviewRestartPoint(Track target, int previewTime, double offset, double fallbackLength = 0)')
    patch(working_beatmap, 'ApplyPreviewRestartPoint(target, previewTime, offset);',
          'ApplyPreviewRestartPoint(target, previewTime, offset, BeatmapInfo.Length);', count=2)
    patch(working_beatmap, '''            if (restartPoint < 0 || restartPoint > target.Length)
                restartPoint = 0.4f * target.Length;''', '''            double length = target.Length > 0 ? target.Length : fallbackLength;

            if (restartPoint < 0 || restartPoint > length)
                restartPoint = 0.4f * length;''')
    patch(working_beatmap, 'target.RestartPoint = Math.Clamp(restartPoint + offset, 0, target.Length);',
          'target.RestartPoint = Math.Clamp(restartPoint + offset, 0, length);')
else:
    patch(working_beatmap, '''            if (Track.RestartPoint < 0 || Track.RestartPoint > Track.Length)
                Track.RestartPoint = 0.4f * Track.Length;''', '''            double length = Track.Length > 0 ? Track.Length : BeatmapInfo.Length;

            if (Track.RestartPoint < 0 || Track.RestartPoint > length)
                Track.RestartPoint = 0.4f * length;''')
    patch(working_beatmap, 'Math.Clamp(Track.RestartPoint + offsetFromPreviewPoint.Value, 0, Track.Length);',
          'Math.Clamp(Track.RestartPoint + offsetFromPreviewPoint.Value, 0, length);')
# The rating of a map which has not been read is the site's.
patch(client / 'Beatmaps/BeatmapDifficultyCache.cs', '            if (localBeatmapInfo == null || localRulesetInfo == null)',
      f'            if (localBeatmapInfo == null || localRulesetInfo == null || {library}.NeedsFiles(localBeatmapInfo))')

# What goes through the player's own maps by itself leaves out the site's, and the stored ones whose files are not read
# yet: the start-up pass would rate them as empty maps (their ratings follow the site's list). That pass also waits for a
# play to end by sleeping, and on the page's one thread it then never would. The music player goes on to the songs that
# were landed on.
patch(client / 'Screens/Menu/IntroScreen.cs', 'var ordered = usableBeatmapSets.AsEnumerable()', f'''var ordered = usableBeatmapSets.AsEnumerable()
                                                   .Where({library}.HasOwnFiles)''')
processor = client / 'Database/BackgroundDataStoreProcessor.cs'
rows = 'foreach (var b in r.All<BeatmapInfo>()'
patch(processor, rows, f'{rows}.Where(b => {library}.HasOwnFiles(b.BeatmapSet))', count=max(1, text_of(processor).count(rows)))
patch(processor, 'private void sleepIfRequired()\n        {', f'private void sleepIfRequired()\n        {{\n            if ({browser})\n                return;\n')
patch(client / 'Overlays/MusicController.cs', '                 .Select(s => new RealmLive<BeatmapSetInfo>(s, realm))', f'''                 .Where({library}.HasOwnFiles)
                 .Select(Live<BeatmapSetInfo> (s) => new RealmLive<BeatmapSetInfo>(s, realm))
                 .Concat({library}.Landed.Select(s => s.ToLive(realm)))''')
patch(client / 'Overlays/Music/PlaylistOverlay.cs', '            beatmapSet.PerformRead(set =>', f'''            if ({library}.OpenFirst(beatmapSet.Value, () => ItemSelected(beatmapSet)))
                return;

            beatmapSet.PerformRead(set =>''')

# Links, scores and rooms can name any map. It is got ready first.
patch(client / 'OsuGame.cs', '            Logger.Log($"Beginning {nameof(PresentBeatmap)} with beatmap {beatmap}");',
      f'''            if ({library}.OpenFirst(beatmap, () => PresentBeatmap(beatmap, difficultyCriteria)))
                return;

            Logger.Log($"Beginning {{nameof(PresentBeatmap)}} with beatmap {{beatmap}}");''')
patch(client / 'OsuGame.cs', '            Debug.Assert(databasedBeatmap != null);', f'''            Debug.Assert(databasedBeatmap != null);

            if ({library}.OpenFirst(databasedBeatmap.BeatmapSet, () => PresentScore(score, presentType)))
                return;''')
# Getting to a screen that can show it may take a while, and what was read of a stored map is let go of by then.
patch(client / 'OsuGame.cs', '                // Find beatmaps that match our predicate.', f'''                if ({library}.OpenFirst(beatmap, () => PresentBeatmap(beatmap, difficultyCriteria)))
                    return;

                // Find beatmaps that match our predicate.''')
patch(client / 'OsuGame.cs', '                Logger.Log($"{nameof(PresentScore)} updating beatmap (', f'''                if ({library}.OpenFirst(databasedBeatmap.BeatmapSet, () => PresentScore(score, presentType)))
                    return;

                Logger.Log($"{{nameof(PresentScore)}} updating beatmap (''')
patch(client / 'Screens/OnlinePlay/OnlinePlayBeatmapAvailabilityTracker.cs', '                        bool available = queryBeatmap().Any();',
      f'''                        var map = {library}.Find(queryBeatmap().AsEnumerable().MinBy(b => {library}.IsReplaced(b.BeatmapSet)), beatmap.OnlineID);

                        if (map != null && {library}.NeedsFiles(map))
                        {{
                            availability.Value = BeatmapAvailability.Importing();
                            {library}.Prepare(map.Detach(), ready => Scheduler.AddDelayed(() => Scheduler.AddOnce(updateAvailability), ready ? 0 : 5000));
                            break;
                        }}

                        // Uploaded since the page was opened. The site is asked now, and now and then if it says no.
                        if (map == null && !{library}.CanOpen(beatmap.BeatmapSet))
                        {{
                            if (availability.Value.State != DownloadState.NotDownloaded)
                                availability.Value = BeatmapAvailability.Importing();

                            {library}.Open(beatmap.BeatmapSet, ready =>
                            {{
                                if (PlaylistItem.Value?.Beatmap.OnlineID != beatmap.OnlineID)
                                    return;

                                if (!ready)
                                    availability.Value = BeatmapAvailability.NotDownloaded();

                                Scheduler.AddDelayed(() =>
                                {{
                                    if (PlaylistItem.Value?.Beatmap.OnlineID == beatmap.OnlineID)
                                        updateAvailability();
                                }}, ready ? 0 : 30000);
                            }});
                            break;
                        }}

                        bool available = map != null;''')
# Its entry in the room's list looks for the map once, which can be before that. There is nothing for its button to do.
patch(client / 'Screens/OnlinePlay/DrawableRoomPlaylistItem.cs', 'if (beatmapManager.QueryBeatmap(b => b.MD5Hash == ',
      f'if (!{browser_anywhere} && beatmapManager.QueryBeatmap(b => b.MD5Hash == ')
patch(client / 'Screens/OnlinePlay/OnlinePlayFreestyleSelect.cs', 'r.All<BeatmapInfo>().FirstOrDefault(b => b.OnlineID == beatmapId);',
      f'{library}.Find(r.All<BeatmapInfo>().Where(b => b.OnlineID == beatmapId).AsEnumerable().MinBy(b => {library}.IsReplaced(b.BeatmapSet)), beatmapId);')
spectating = client / 'Screens/Spectate/SpectatorScreen.cs'
patch(spectating, 'foreach (int c in changes.InsertedIndices) beatmapUpdated(items[c]);',
      f'foreach (int c in changes.InsertedIndices.Where(c => !{library}.IsLibrary(items[c].ID))) beatmapUpdated(items[c]);')
patch(spectating, '''beatmaps.QueryBeatmap($@"{nameof(BeatmapInfo.OnlineID)} == $0 AND ({nameof(BeatmapInfo.LastOnlineUpdate)} == nil OR {nameof(BeatmapInfo.MD5Hash)} == {nameof(BeatmapInfo.OnlineMD5Hash)})", beatmapId)''',
      'beatmaps.QueryBeatmap(b => b.OnlineID == beatmapId && (b.LastOnlineUpdate == null || b.MD5Hash == b.OnlineMD5Hash))')
patch(spectating, '''beatmaps.QueryBeatmap($@"{nameof(BeatmapInfo.OnlineID)} == $0 AND {nameof(BeatmapInfo.MD5Hash)} == $1", beatmapId, onlineChecksum);''',
      'beatmaps.QueryBeatmap(b => b.OnlineID == beatmapId && b.MD5Hash == onlineChecksum);')
# A map that was uploaded or updated since the page was opened is asked for, and the play starts once it is here.
patch(spectating, '''                if (resolvedBeatmap == null)
                {
''', f'''                if (resolvedBeatmap == null && !string.IsNullOrEmpty(onlineChecksum))
                {{
                    int setId = lookup.Response!.Beatmaps.First(b => b.OnlineID == beatmapId).OnlineBeatmapSetID;

                    {library}.Renew(setId, _ => Scheduler.AddDelayed(() =>
                    {{
                        if (isCurrentState(userId, spectatorState))
                            startGameplay(userId);
                    }}, {library}.Find(beatmapId)?.MD5Hash == onlineChecksum ? 0 : 5000));
                    return;
                }}

                if (resolvedBeatmap == null)
                {{
''')
patch(spectating, '                pendingStarts[userId] = new PendingStart(spectatorState, resolvedRuleset, resolvedBeatmap);',
      f'''                if ({library}.NeedsFiles(resolvedBeatmap))
                {{
                    {library}.Prepare(resolvedBeatmap, ready =>
                    {{
                        if (ready && !IsDisposed && isCurrentState(userId, spectatorState))
                            startGameplay(userId);
                    }});
                    return;
                }}

                pendingStarts[userId] = new PendingStart(spectatorState, resolvedRuleset, resolvedBeatmap);''')

# Nothing is downloaded: every map counts as installed, so nothing offers it. "Update" on a copy that was put here from a
# file takes the site's version, which is there once the copy is gone. One of the site's own is asked for again: its row
# holds what the player did with it.
patch(client / 'Online/BeatmapDownloadTracker.cs', '            Downloader.DownloadBegan += downloadBegan;', '''            if (TrackedItem.OnlineID > 0)
            {
                UpdateState(DownloadState.LocallyAvailable);
                return;
            }

            Downloader.DownloadBegan += downloadBegan;''')
downloads = client / 'Beatmaps/BeatmapModelDownloader.cs'
patch(downloads, 'public virtual void Download(IBeatmapSetInfo model, bool isAutomaticDownload = false, bool? noVideoOverride = null)\n        {',
      f'''public virtual void Download(IBeatmapSetInfo model, bool isAutomaticDownload = false, bool? noVideoOverride = null)
        {{
            if ({browser_anywhere})
                return;
''')
patch(downloads, 'public void DownloadAsUpdate(BeatmapSetInfo originalModel) => Download(new DownloadBeatmapSetRequest(originalModel, PreferNoVideo.Value), originalModel);',
      f'''public void DownloadAsUpdate(BeatmapSetInfo originalModel)
        {{
            if ({library}.IsLibrary(originalModel.ID))
                {library}.Renew(originalModel.OnlineID);
            else if ({library}.Has(originalModel.OnlineID))
            {{
                beatmapManager?.Delete(originalModel);
                {library}.FollowCollections();
            }}
        }}''')
patch(client / 'Overlays/FirstRunSetupOverlay.cs', '            AddStep<ScreenRecommendedMaps>(() => recommendedBeatmapSets.Value?.Count != 0);\n', '')
# Importing a set from a file leaves the row of the site's alone, which the set's own copy now stands in front of.
importer = client / 'Beatmaps/BeatmapImporter.cs'
patch(importer, '                    existingSetWithSameOnlineID.DeletePending = true;', f'''                    if ({library}.IsLibrary(existingSetWithSameOnlineID.ID))
                        continue;

                    existingSetWithSameOnlineID.DeletePending = true;''')
patch(importer, 'existingBeatmaps.AddRange(realm.All<BeatmapInfo>().Where(b => b.OnlineID == id));',
      f'existingBeatmaps.AddRange(realm.All<BeatmapInfo>().Where(b => b.OnlineID == id && !{library}.IsLibrary(b.ID)));')
# Until a deleted set was cleaned up in one go, each visit took one difficulty off it and kept the difficulty's row, which
# then stands in the way of the same map from a file.
patch(client / 'Database/RealmAccess.cs', '                    var pendingDeleteSets = realm.All<BeatmapSetInfo>().Where(s => s.DeletePending);\n', '''                    foreach (var lost in realm.All<BeatmapInfo>().Where(b => b.BeatmapSet == null || !b.BeatmapSet.Beatmaps.Contains(b)))
                        realm.Remove(lost);

                    var pendingDeleteSets = realm.All<BeatmapSetInfo>().Where(s => s.DeletePending);
''')
# The site says when a set changed.
patch(client / 'Beatmaps/BeatmapOnlineChangeIngest.cs', '                    var matchingSet = r.All<BeatmapSetInfo>().FirstOrDefault(s => s.OnlineID == id);',
      f'''                    {library}.MarkStale(id);
                    var matchingSet = r.All<BeatmapSetInfo>().FirstOrDefault(s => s.OnlineID == id && !{library}.IsLibrary(s.ID));''')
patch(select / 'RealmPopulatingOnlineLookupSource.cs', '            var onlineBeatmaps = onlineBeatmapSet.Beatmaps.ToDictionary(b => b.OnlineID);',
      '''            BrowserLibrary.Refresh(onlineBeatmapSet);

            var onlineBeatmaps = onlineBeatmapSet.Beatmaps.ToDictionary(b => b.OnlineID);''')

# Decode network images asynchronously. Keep local textures synchronous and leave
# both online sources behind the game's own domain and loopback policy.
textures = fw / 'Graphics/Textures/TextureStore.cs'
patch(textures, 'public class TextureStore : ITextureStore', 'public partial class TextureStore : ITextureStore')
patch(textures, 'uploadStore.Dispose();', 'BrowserOnlineSource?.Dispose();\n                uploadStore.Dispose();')
patch(client / 'OsuGameBase.cs', '''new NamespacedResourceStore<byte[]>(Resources, @"Textures")));
            largeStore.AddTextureSource(new TextureLoaderStore(createOnlineResourceStore()));''',
      '''new NamespacedResourceStore<byte[]>(Resources, @"Textures")))
            {
                BrowserOnlineSource = createOnlineResourceStore()
            };''')
cache = client / 'Graphics/OnlineAssetCachingStore.cs'
# The game has a store of its own for online pictures since it asks again for one that failed to load.
picture_store = 'OnlineTextureStore' if (client / 'Graphics/OnlineTextureStore.cs').exists() else 'LargeTextureStore'
patch(cache, f'new {picture_store}(host.Renderer, new TextureLoaderStore(onlineStore));',
      f'new {picture_store}(host.Renderer) {{ BrowserOnlineSource = onlineStore }};')
patch(cache, '            onlineStore.Dispose();\n', '')  # the texture store now owns its source
patch(cache, '        public Texture? Get(string url)', '''        public void LoadImage(osu.Framework.Graphics.Sprites.Sprite sprite, string url)
            => largeTextureStore.LoadImage(sprite, url);

        public Texture? Get(string url)''')
for path, assignment, load in [
    ('Beatmaps/Drawables/OnlineBeatmapSetCover', 'Texture = textures.Get(resource);', 'textures.LoadImage(this, resource);'),
    ('Users/Drawables/DrawableTeamFlag', 'sprite.Texture = textures.Get(team.FlagUrl);', 'textures.LoadImage(sprite, team.FlagUrl);'),
    ('Overlays/News/NewsPostBackground', 'Texture = store.Get(createUrl(sourceUrl));', 'store.LoadImage(this, createUrl(sourceUrl));'),
    ('Overlays/OverlayHeaderBackground', 'Texture = textures.Get(textureName);', 'textures.LoadImage(this, textureName);'),
    ('Graphics/Backgrounds/Background', 'Sprite.Texture = textures.Get(textureName);', 'textures.LoadImage(Sprite, textureName);'),
]:
    if still_there(client / (path + '.cs')):
        patch(client / (path + '.cs'), assignment, load)
# Medals had images of their own online until the game stopped showing them.
medal = client / 'Overlays/MedalSplash/DrawableMedal.cs'
if medal.exists() and 'largeTextures' in text_of(medal):
    patch(medal, 'medalSprite.Texture = largeTextures.Get(medal.ImageUrl);', 'largeTextures.LoadImage(medalSprite, medal.ImageUrl);')

patch(client / 'Users/Drawables/DrawableAvatar.cs', '''            if (user != null && user.OnlineID > 1 && (user as APIUser)?.AvatarUrl is string avatarUrl)
                Texture = onlineTextures.Get(avatarUrl);

            Texture ??= textures.Get(@"Online/avatar-guest");''', '''            Texture = textures.Get(@"Online/avatar-guest");
            if (user != null && user.OnlineID > 1 && (user as APIUser)?.AvatarUrl is string avatarUrl)
                onlineTextures.LoadImage(this, avatarUrl);''')
patch_region(client / 'Users/CoverBackground.cs', '                    InternalChild = new Sprite', '            protected override void LoadComplete()', [
    ('InternalChild = new Sprite', 'var sprite = new Sprite'),
    ('                        Texture = textures.Get(cover.CoverUrl),\n', ''),
    ('                    };', '''                    };
                    InternalChild = sprite;
                    textures.LoadImage(sprite, cover.CoverUrl);'''),
])
online_play = client / 'Screens/OnlinePlay/Components/OnlinePlayBackgroundScreen.cs'
patch(online_play, '            private void load(BeatmapLookupCache lookupCache, LargeTextureStore textures, CancellationToken cancellationToken)',
      '''            private void load(BeatmapLookupCache lookupCache, LargeTextureStore textures, CancellationToken cancellationToken)
                => _ = loadCover(lookupCache, textures, cancellationToken);

            private async System.Threading.Tasks.Task loadCover(BeatmapLookupCache lookupCache, LargeTextureStore textures, CancellationToken cancellationToken)''')
patch(online_play, 'lookupCache.GetBeatmapAsync(beatmapId, cancellationToken).GetResultSafely()', 'await lookupCache.GetBeatmapAsync(beatmapId, cancellationToken)')
patch(online_play, 'Sprite.Texture = textures.Get(coverImage);', 'textures.LoadImage(Sprite, coverImage);')

# Beatmap videos are neither downloaded nor played: a set's video can be many times the size of the
# rest of it, and the browser has no video decoder. Every download asks the site for the set without
# its video (the site keeps a video that is also the set's audio), the set overlay offers that one
# download, and the "prefer downloads without video" setting, which no longer chooses anything, is
# hidden. A set that still holds a video (a local import) plays with its background image.
patch(client / 'Online/API/Requests/DownloadBeatmapSetRequest.cs', 'this.noVideo = noVideo;', f'this.noVideo = noVideo || {browser_anywhere};')
patch(client / 'Overlays/BeatmapSet/BeatmapSetHeaderContent.cs', '''                    downloadButtonsContainer.Child = new HeaderDownloadButton(BeatmapSet.Value);
                    if (BeatmapSet.Value.HasVideo)
                        downloadButtonsContainer.Add(new HeaderDownloadButton(BeatmapSet.Value, true));''', f'''                    downloadButtonsContainer.Child = new HeaderDownloadButton(BeatmapSet.Value, {browser_anywhere} && BeatmapSet.Value.HasVideo);
                    if (BeatmapSet.Value.HasVideo && !{browser_anywhere})
                        downloadButtonsContainer.Add(new HeaderDownloadButton(BeatmapSet.Value, true));''')
patch(client / 'Overlays/Settings/Sections/Online/ContentDownloadSettings.cs', '                    Keywords = new[] { "no-video" },\n',
      f'                    Keywords = new[] {{ "no-video" }},\n                    CanBeShown = {{ Value = !{browser_anywhere} }},\n')
patch(client / 'Storyboards/Drawables/DrawableStoryboardVideo.cs', '''        private void load(TextureStore textureStore, StoryboardTriggerController triggerController)
        {
''', f'''        private void load(TextureStore textureStore, StoryboardTriggerController triggerController)
        {{
            if ({browser_anywhere})
                return;

''')
# Nor is there a video decoder to accelerate.
patch(client / 'Overlays/Settings/Sections/GraphicsSection.cs', '                new VideoSettings(),\n', '')

banner = client / 'Screens/Menu/OnlineMenuBanner.cs'
if still_there(banner):
    patch(banner, region(text_of(banner), '                Texture? texture = textureStore.Get(Image.Image);', '                Action = () =>', banner), '''                var image = new Sprite();
                Children = new Drawable[] { image, flash = new Sprite { Blending = BlendingParameters.Additive } };
                float scale = Image.Image.Contains(@"@2x") ? 2 : 1;
                textureStore.LoadImage(image, Image.Image, scale);
                textureStore.LoadImage(flash, Image.Image, scale);

''')

# NMeCab 0.10.1 normally memory-maps IPAdic. In WebAssembly, pin the decompressed
# arrays received from the page and share them with the lyric importer's two indexes.
mecab_rev = '19ff2f755af978fbb572a8261b112a2ca26c8e66'
mecab_archive = build / 'mecab.tar.gz'
if not mecab_archive.exists():
    subprocess.run(['curl', '-fLsS', f'https://codeload.github.com/komutan/NMeCab/tar.gz/{mecab_rev}', '-o', mecab_archive], check=True)
if hashlib.sha256(mecab_archive.read_bytes()).hexdigest() != '05cf9ebc91a66b8146643d5de6dfa8378087b6b68fbeff38af189802272ac8d0':
    raise SystemExit('Unexpected NMeCab archive digest')
mecab_root = build / f'NMeCab-{mecab_rev}'
mecab = mecab_root / 'src/LibNMeCab'
with tarfile.open(mecab_archive) as tar:
    for entry in tar:
        if entry.isfile() and (entry.name.startswith(f'{mecab_root.name}/src/LibNMeCab/') or Path(entry.name).name in ('COPYING', 'LGPL')):
            tar.extract(entry, build, filter='data')
(mecab / 'LibNMeCab.csproj').write_text('''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Version>0.10.1</Version>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
''')
shutil.copyfile(src / 'MemoryMappedFileLoader.cs', mecab / 'Core/MemoryMappedFileLoader.cs')
patch(mecab / 'Core/CharProperty.cs', 'new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read)',
      'new MemoryStream(MemoryMappedFileLoader.Read(fileName), writable: false)')

rules = game / 'typebeat.Game.Rulesets.TypeBeat'
project = rules / 'typebeat.Game.Rulesets.TypeBeat.csproj'
# The game's project passes a package on to the ruleset's, but not an assembly.
patch(project, '<PackageReference Include="Kawazu" Version="1.1.4" />',
      '<Reference Include="Kawazu"><HintPath>../../assets/Kawazu.dll</HintPath></Reference>' + resources_reference)
patch(project, '<PackageReference Include="LibNMeCab.IpaDicBin" Version="0.10.0" />',
      f'<ProjectReference Include="../../{mecab_root.name}/src/LibNMeCab/LibNMeCab.csproj" />')
for suffix, count in [('', 2), ('.SurfaceReadings', 1)]:
    patch(rules / f'Import/JapaneseLyricGenerator{suffix}.cs', 'File.ReadAllBytes(', 'NMeCab.Core.MemoryMappedFileLoader.Read(', count)

# Only making a map looks up how Chinese characters are read, so that dictionary is left out.
shutil.rmtree(rules / 'Resources/mandarin', ignore_errors=True)

# Maps are made in the installed game: the map editor, Import (a song and its lyrics), submitting a map
# and reviewing one. Whatever would open them says that they are unavailable instead, as does a way in
# that is missing here (see BrowserGame). Playing a finished map from a file still works.
shutil.copy2(src / 'Game/BrowserUnavailable.cs', client / 'Overlays')
for selector in (solo, select / 'Legacy/SoloSongSelect.cs'):
    if still_there(selector):
        patch(selector, '() => SelectAndRun(beatmap, openEditor))', 'BrowserUnavailable.Notify)')
patch(client / 'Screens/Menu/MainMenu.cs', 'Buttons.OnImportLyrics = () => this.Push(new ImportLyricsScreen());', 'Buttons.OnImportLyrics = BrowserUnavailable.Notify;')
for path, method in [
    ('Screens/ImportLyrics/LyricImportManager', 'private void routeToScreen(string[] paths)'),
    ('OsuGame', 'public void PresentMapReview(int setId, long reviewId, bool withAnswered = false)'),
    ('OsuGame', 'public void HandleTimestamp(string timestamp)'),
]:
    patch(client / (path + '.cs'), f'        {method}\n        {{\n', f'''        {method}
        {{
            if ({browser_anywhere})
            {{
                Overlays.BrowserUnavailable.Notify();
                return;
            }}

''')


def unavailable(path, start, end):
    """Wraps the control written from start through end, which then says that it is unavailable when used."""
    control = region(text_of(path), start, end, path)
    if control != MISSING:
        patch(path, control + end, f'new Overlays.BrowserUnavailable({control}{end})')


# So do the settings that change nothing in a browser tab: the renderer, frame rate, threads and garbage
# collection, which are the browser's, the editor's font, and the local aligner, whose step of the
# first-run setup is left out. (The game itself shows its folder and Discord settings on desktops only.)
renderer = client / 'Overlays/Settings/Sections/Graphics/RendererSettings.cs'
unavailable(renderer, 'new SettingsItemV2(new RendererDropdown', '@"directx" },\n                }')
unavailable(renderer, 'new SettingsItemV2(new FormEnumDropdown<FrameSync>', '@"framerate" },\n                }')
unavailable(renderer, 'new SettingsItemV2(new FormEnumDropdown<ExecutionMode>', '\n                })')
unavailable(client / 'Overlays/Settings/Sections/DebugSettings/MemorySettings.cs',
            'new SettingsItemV2(latencyModeDropdown = new FormEnumDropdown<GCLatencyMode>', '\n            })')
unavailable(rules / 'UI/TypeBeatSettingsSubsection.cs',
            'new SettingsItemV2(new FormCheckBox\n                {\n                    Caption = "Use typing font in Editor",', '\n                })')
aligner = rules / 'UI/TypeBeatExperimentalSettingsSubsection.cs'
unavailable(aligner, 'new SettingsItemV2(new FormCheckBox', '\n                })')
for button in ('installButton', 'demucsButton'):
    unavailable(aligner, f'{button} = new InstallAlignerButton', '\n                    }')
patch(client / 'Overlays/FirstRunSetupOverlay.cs', '            AddStep<ScreenLocalAligner>(() => !RuntimeInfo.IsMobile);\n', '')

# So does the screenshot key. (On F12 it opens the browser's own tools as well.)
patch(client / 'Graphics/ScreenshotManager.cs', '                case GlobalAction.TakeScreenshot:\n', f'''                case GlobalAction.TakeScreenshot or GlobalAction.TakeAndUploadScreeshot when {browser}:
                    Overlays.BrowserUnavailable.Notify();
                    return true;

                case GlobalAction.TakeScreenshot:
''')

# Erasing a word and selecting back to a typo are on Command on a Mac by default. A visit from before that has them on Ctrl
# in its library (see MacKeyBindings.cs).
patch(rules / 'TypeBeatRuleset.cs', 'RecoveryGestureModifierFor(RuntimeInfo.OS)',
      'RecoveryGestureModifierFor(osu.Framework.Platform.Browser.BrowserGameHost.IsMac ? RuntimeInfo.Platform.macOS : RuntimeInfo.OS)')

# With no video played (see "Beatmap videos" above), a video in the set is no backdrop for the stage.
patch(rules / 'UI/StageBackdrop.cs', 'StoryboardVideo video => storyboard.GetStoragePathFromStoryboardPath(video.Path) != null,',
      f'StoryboardVideo video => !{browser_anywhere} && storyboard.GetStoragePathFromStoryboardPath(video.Path) != null,')

# Same parse, text classifier and Division constructor as Kawazu 1.1.4 GetDivisions,
# without its Task.Run or the ruleset's outer synchronous wait.
reading = rules / 'Beatmaps/JapaneseReading.cs'
patch(reading, 'using System.Threading.Tasks;', 'using NMeCab.Specialized;')
patch(reading, 'Lazy<KawazuConverter> converter = new Lazy<KawazuConverter>(() => new KawazuConverter(JapaneseDictionary.UnpackedDirectory));',
      'Lazy<MeCabIpaDicTagger> tagger = new Lazy<MeCabIpaDicTagger>(() => MeCabIpaDicTagger.Create());')
patch(reading, region(text_of(reading), '            // Kawazu awaits', '\n        }', reading),
      '''            lock (gate)
                return tagger.Value.Parse(source).Select(node => new Division(node, Utilities.GetTextType(node.Surface), RomajiSystem.Hepburn)).ToList();''')

if failures:
    if args.failures:
        args.failures.write_text(json.dumps(failures, indent=2) + '\n')
    raise SystemExit(f'{len(failures)} browser patches no longer apply to the pinned game or framework (listed above).')
if args.failures:
    args.failures.write_text('[]\n')
if args.check:
    print('Every browser patch applies.')
    raise SystemExit(0)

# The packs depend only on the pinned resources, the pinned framework's shaders and the two tools.
assets = build / 'assets'
outputs = [assets / 'typebeat.Game.Resources.dll', assets / 'core.pack', assets / 'fonts.pack', assets / 'samples.pack', assets / 'extra.pack', assets / 'shaders.pack']
outputs += [assets / name for name in ('Kawazu.dll', 'char.bin.pack', 'matrix.bin.pack', 'sys.dic.pack', 'unk.dic.pack', 'ipadic.txt', 'logo.png', 'menu-background-4.jpg')]
inputs = [f for name in ('PlayAssets', 'PlayShaders') for f in (root / 'tools' / name).iterdir() if f.suffix in ('.cs', '.csproj')]
# The resources the packs are cut from are checked against the payload digest pinned for their version.
pinned_resources = json.loads((src / 'upstream.json').read_text())['typebeat.Game.Resources']
if pinned_resources['version'] != resources_version:
    raise SystemExit(f"The game references typebeat.Game.Resources {resources_version} but src/Typebeat.Play/upstream.json pins "
                     f"{pinned_resources['version']}: run python3 src/Typebeat.Play/update.py --sync")
package = root / f'external/packages/typebeat.Game.Resources.{resources_version}.nupkg'
if package.exists():
    inputs.append(package)
# Which resources and framework the packs were cut from, so moving either pin rebuilds them.
stamp = assets / 'built-from.txt'
built_from = f"typebeat.Game.Resources {resources_version} ({pinned_resources['payload'][:12]}), osu-framework {rev}\n"
if (not all(o.exists() for o in outputs) or min(o.stat().st_mtime for o in outputs) < max(i.stat().st_mtime for i in inputs)
        or not stamp.exists() or stamp.read_text() != built_from):
    subprocess.run(['dotnet', 'run', '--project', root / 'tools/PlayAssets', '-c', 'Release', '--', assets, pinned_resources['payload'],
                    *([package] if package.exists() else [])], check=True)
    subprocess.run(['dotnet', 'run', '--project', root / 'tools/PlayShaders', '-c', 'Release', '--', assets / 'core.pack', assets / 'shaders.pack'], check=True)
    stamp.write_text(built_from)

with (assets / 'notices.txt').open('wb') as notices:
    notices.write(b'Kawazu 1.1.4 by Cutano (GetTextType exposed for single-threaded use)\n')
    notices.write(f'NMeCab source https://github.com/komutan/NMeCab/tree/{mecab_rev}\nBrowser changes to the dictionary loader and CharProperty are included below.\n'.encode())
    for path in [assets / 'ipadic.txt', mecab_root / 'COPYING', mecab_root / 'LGPL', mecab / 'Core/CharProperty.cs', src / 'MemoryMappedFileLoader.cs']:
        notices.write(b'\n' + path.read_bytes() + b'\n')
