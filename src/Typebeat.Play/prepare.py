"""Generate the browser build's source overlay. Neither upstream checkout is edited.

The overlay is the pinned client (external/typebeat-osu) and the pinned osu-framework, copied into
.local/play and changed only where a browser tab differs from a desktop: one thread, no native
libraries (BASS, SDL, Realm, SPIR-V), WebGL2 for OpenGL ES and Web Audio for BASS. Every change is an
exact-text patch that fails loudly if upstream moves, so a submodule bump cannot silently drift.
"""
from pathlib import Path
import hashlib
import re
import shutil
import subprocess
import tarfile

src = Path(__file__).resolve().parent
root = src.parents[1]
build = root / '.local/play'
build.mkdir(parents=True, exist_ok=True)
rev = '163d3f6d5f43403781dde2610ec9b5cb064a4858'
archive = build / 'framework.tar.gz'
upstream = root / 'external/typebeat-osu'
if not (upstream / 'typebeat.Game').is_dir():
    raise SystemExit('Run git submodule update --init external/typebeat-osu first')
if not archive.exists():
    subprocess.run(['curl', '-fLsS', f'https://codeload.github.com/ppy/osu-framework/tar.gz/{rev}', '-o', archive], check=True)
if hashlib.sha256(archive.read_bytes()).hexdigest() != '22540cf5bd35fc00c403a34c4511b5076d865d4852d1084f52be4f72ee108d72':
    raise SystemExit('Unexpected framework archive digest')

fw_root = build / f'osu-framework-{rev}'
fw = fw_root / 'osu.Framework'
if fw.exists():
    shutil.rmtree(fw)
with tarfile.open(archive) as tar:
    for f in tar:
        if f.isfile() and f.name.split('/')[1] in ['osu.Framework', 'LICENCE', 'CodeAnalysis', 'Directory.Build.props', 'osu-framework.licenseheader', 'assets']:
            tar.extract(f, build, filter='data')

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


def patch(path, old, new, count=1):
    text = path.read_text()
    found = text.count(old)
    if found != count:
        raise RuntimeError(f'Upstream change in {path}: expected {count} of {old!r}, found {found}')
    path.write_text(text.replace(old, new))


browser = 'OperatingSystem.IsBrowser()'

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

# ---------------------------------------------------------------------------------------------
# Client
# ---------------------------------------------------------------------------------------------

client = game / 'typebeat.Game'

csproj = client / 'typebeat.Game.csproj'
patch(csproj, '<PackageReference Include="ppy.osu.Framework" Version="2026.1203.0"/>', f'<ProjectReference Include="../../osu-framework-{rev}/osu.Framework/osu.Framework.csproj"/>')
# Realm is native; the client's models are kept by a managed in-memory database with the same API.
patch(csproj, '<PackageReference Include="Realm" Version="20.1.0"/>', '<ProjectReference Include="../../../../src/Typebeat.Realm/Realm.csproj"/>')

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

api = client / 'Online/API/APIAccess.cs'
patch(api, 'new WebException(', f'{net}.WebException(', count=2)
patch(api, '(we.Response as HttpWebResponse)?.StatusCode', f'({net}.Response(we) as HttpWebResponse)?.StatusCode')
patch(api, '(we.Status == WebExceptionStatus.UnknownError', f'({net}.Status(we) == WebExceptionStatus.UnknownError')
patch(client / 'Online/Notifications/WebSocket/WebSocketNotificationsClient.cs', 'throw new WebException(', f'throw {net}.WebException(')
patch(client / 'Utils/SentryLogger.cs', 'return we.Status == WebExceptionStatus.Timeout;', f'return {net}.Status(we) == WebExceptionStatus.Timeout;')

# File choosers open the browser's file picker instead of browsing the (empty) in-memory disk.
patch(client / 'Graphics/UserInterfaceV2/FormFileSelector.cs', '''        protected override bool OnClick(ClickEvent e)
        {
            this.ShowPopover();''', f'''        protected override bool OnClick(ClickEvent e)
        {{
            if ({browser})
            {{
                if (!Current.Disabled)
                    osu.Framework.Platform.Browser.BrowserFiles.Pick(handledExtensions, false, paths => host.UpdateThread.Scheduler.Add(() =>
                    {{
                        if (!IsDisposed && paths.Length > 0)
                            Current.Value = new FileInfo(paths[0]);
                    }}));
                return true;
            }}

            this.ShowPopover();''')

# The API client blocks a thread per request loop; until it runs on the page's event loop, start offline.
patch(client / 'Online/API/APIAccess.cs', '            thread.Start();\n        }', f'            if (!{browser}) thread.Start();\n        }}')

# The packs depend only on the pinned resources, the pinned framework's shaders and the two tools.
assets = build / 'assets'
outputs = [assets / 'typebeat.Game.Resources.dll', assets / 'core.pack', assets / 'extra.pack', assets / 'shaders.pack']
inputs = [root / 'tools/PlayAssets/Program.cs', root / 'tools/PlayShaders/Program.cs']
if not all(o.exists() for o in outputs) or min(o.stat().st_mtime for o in outputs) < max(i.stat().st_mtime for i in inputs):
    subprocess.run(['dotnet', 'run', '--project', root / 'tools/PlayAssets', '-c', 'Release', '--', assets], check=True)
    subprocess.run(['dotnet', 'run', '--project', root / 'tools/PlayShaders', '-c', 'Release', '--', assets / 'core.pack', assets / 'shaders.pack'], check=True)
patch(csproj, '<PackageReference Include="typebeat.Game.Resources" Version="2026.1025.0"/>',
      '<Reference Include="typebeat.Game.Resources"><HintPath>../../assets/typebeat.Game.Resources.dll</HintPath></Reference>')
