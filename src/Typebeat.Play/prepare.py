"""Generate a browser-only source overlay. Neither upstream checkout is edited."""
from pathlib import Path
import hashlib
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
    subprocess.run(['curl','-fLsS',f'https://codeload.github.com/ppy/osu-framework/tar.gz/{rev}', '-o',archive],check=True)
if hashlib.sha256(archive.read_bytes()).hexdigest() != '22540cf5bd35fc00c403a34c4511b5076d865d4852d1084f52be4f72ee108d72':
    raise SystemExit('Unexpected framework archive digest')
fw = build / f'osu-framework-{rev}/osu.Framework'
if fw.exists():
    shutil.rmtree(fw)
if not fw.exists():
    with tarfile.open(archive) as tar:
        for f in tar:
            if f.isfile() and f.name.split('/')[1] in ['osu.Framework','LICENCE','CodeAnalysis','Directory.Build.props','osu-framework.licenseheader','assets']:
                tar.extract(f,build,filter='data')
game = build / 'game'
for item in ('typebeat.Game','typebeat.Game.Rulesets.TypeBeat','Directory.Build.props','CodeAnalysis','FodyWeavers.xml','app.manifest','typebeat.licenseheader','assets','tools/upstream-sync/UPSTREAM'):
    target = game / item
    original = upstream / item
    if original.is_dir():
        if target.exists():
            shutil.rmtree(target)
        shutil.copytree(original,target,ignore=shutil.ignore_patterns('bin','obj'))
    elif original.is_file():
        target.parent.mkdir(parents=True,exist_ok=True)
        shutil.copy2(original,target)

def patch(path, old, new):
    text = path.read_text()
    if old not in text:
        raise RuntimeError(f'Upstream change in {path} at {old}')
    path.write_text(text.replace(old,new))

project = fw / 'osu.Framework.csproj'
patch(project,'</Project>', '''  <ItemGroup Label="BrowserFiles">
    <Compile Include="../../../../src/Typebeat.Play/Framework/*.cs" />
  </ItemGroup>
</Project>''')
patch(game / 'typebeat.Game/typebeat.Game.csproj', '<PackageReference Include="ppy.osu.Framework" Version="2026.1203.0"/>',
      f'<ProjectReference Include="../../osu-framework-{rev}/osu.Framework/osu.Framework.csproj"/>')
patch(fw / 'RuntimeInfo.cs','if (OS == 0)\n                throw','if (OperatingSystem.IsBrowser()) OS = Platform.Browser;\n            if (OS == 0)\n                throw')
patch(fw / 'RuntimeInfo.cs','Android = 5\n','Android = 5, Browser = 6\n')
scheduler = fw / 'Threading/ThreadedTaskScheduler.cs'
patch(scheduler,'threads = Enumerable.Range','threads = OperatingSystem.IsBrowser() ? [] : Enumerable.Range')
patch(scheduler,'tasks.Add(task);','if (OperatingSystem.IsBrowser()) { ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task)); return; }\n                tasks.Add(task);')
patch(scheduler,'=> threads.Length;', '=> Math.Max(1, threads.Length);')
patch(fw / 'Graphics/Textures/TextureUpload.cs','if (loadUsingStbi(', 'if (!OperatingSystem.IsBrowser() && loadUsingStbi(')
menu = game / 'typebeat.Game/Screens/Menu'
button = menu / 'ButtonSystem.cs'
patch(button,'private IAPIProvider api', 'private IAPIProvider? api')
patch(button,'AudioManager audio, IdleTracker? idleTracker, GameHost host','AudioManager? audio, IdleTracker? idleTracker, GameHost? host')
patch(button,'if (host.CanExit)','if (host?.CanExit != false)')
patch(button,'if (api.State.Value != APIState.Online)','if (api != null && api.State.Value != APIState.Online)')
patch(menu/'MainMenuButton.cs','load(AudioManager audio)','load(AudioManager? audio)')
logo = menu / 'OsuLogo.cs'
patch(logo,'[BackgroundDependencyLoader]\n        private void load(TextureStore textures, AudioManager audio)', '[BackgroundDependencyLoader(true)]\n        private void load(TextureStore textures, AudioManager audio)')
patch(logo,'[Resolved]\n        private MusicController', '[Resolved(CanBeNull = true)]\n        private MusicController')
patch(logo,'if (musicController.CurrentTrack.IsRunning)', 'if (musicController?.CurrentTrack.IsRunning == true)')
patch(logo,'sampleClick.GetChannel();','sampleClick?.GetChannel();')
patch(logo,'sampleClickChannel.Play();','sampleClickChannel?.Play();')
for file in [button,logo,menu/'MainMenuButton.cs']:
    patch(file,'audio.Samples.Get','audio?.Samples.Get')
patch(fw / 'Graphics/Rendering/Dummy/DummyRenderer.cs', 'public sealed class DummyRenderer', 'public class DummyRenderer')
visual = menu/'MenuLogoVisualisation.cs'
patch(visual,'[BackgroundDependencyLoader]', '[BackgroundDependencyLoader(true)]')
patch(visual,'this.colours = colours;', 'this.colours = colours;\n            if (api == null || skinManager == null) { Colour = colours.Pink; return; }')
patch(fw / 'IO/Stores/GlyphStore.cs', 'string hash = s.ComputeMD5Hash();','string hash = AssetName;')

# Keep the production judgement switches tied to the exact pinned source.
ruleset = (upstream/'typebeat.Game.Rulesets.TypeBeat/UI/DrawableTypeBeatRuleset.cs').read_text()
settings = ruleset.split('var created = new TypingEngine(',1)[1].split('{',1)[1].split('};',1)[0]
properties = '\n'.join(x for x in settings.splitlines() if x.strip() and not x.strip().startswith('//'))
(build/'Engine.g.cs').write_text('''using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;
using typebeat.Game.Rulesets.TypeBeat.Mods;
public static partial class Player
{
    private static TypingEngine CreateEngine(LyricBeatmap map)
    {
        var created = new TypingEngine(map, literate: Has<TypeBeatModLiterate>(),
            shorthand: Has<TypeBeatModShorthand>(), spaceless: Has<TypeBeatModSpaceless>())
        {
''' + properties + '''
        };
        created.JapaneseRomajiInput = created.UsesJapaneseRomaji;
        TypingEngineMods.Apply(created,enabled);
        return created;
    }
}
''')
patch(menu.parent / 'Select/HandCard.cs', 'new HoverSounds(),', '')

subprocess.run(['dotnet','run','--project',root/'tools/PlayAssets','-c','Release','--',build/'assets'],check=True)
patch(game/'typebeat.Game/typebeat.Game.csproj', '<PackageReference Include="typebeat.Game.Resources" Version="2026.1025.0"/>',
      '<Reference Include="typebeat.Game.Resources"><HintPath>../../assets/typebeat.Game.Resources.dll</HintPath></Reference>')

# The normal replay scorer owns the mapping from lyric cells to nested score objects.
# Expose that same registry to the live browser HUD.
patch(game / 'typebeat.Game.Rulesets.TypeBeat/Scoring/TypeBeatReplayScorer.cs',
      'private sealed class CellRegistry','public sealed class CellRegistry')
