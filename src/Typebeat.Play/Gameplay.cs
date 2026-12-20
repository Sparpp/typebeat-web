using typebeat.Game.Rulesets.TypeBeat.Replays;
using System.Runtime.InteropServices.JavaScript;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Timing;
using typebeat.Game.Graphics;
using typebeat.Game.Graphics.Sprites;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;
using typebeat.Game.Rulesets.TypeBeat.UI;

public static partial class Player
{
    private static Song active = Song.Practice;
    private static bool browsing;
    private static Performance performance = null!;
    private static TypingEngine engine = null!;
    private static LyricStage stage = null!;
    private static OsuSpriteText score = null!, accuracy = null!, combo = null!, speed = null!, skip = null!;
    private static readonly ManualClock songClock = new() { Rate = 1, IsRunning = true };
    private static SteadyWpmReadout wpm = new();
    private static string heldKey = "";
    private static int lastHold;
    private static int loadSerial;

    [JSExport]
    public static string Import(string id, byte[] package, bool open)
    {
        var maps = Song.Import(id,package);
        songs.RemoveAll(item=>item.Source == id);
        if (open) selected = songs.Count;
        foreach (var map in maps) map.Map = null;
        songs.AddRange(maps);
        if (open) Go(() => { CloseSession(); Select(); });
        return System.Text.Json.JsonSerializer.Serialize(maps.Select(m=> new[] {m.Title,m.Artist,m.Version,m.File}));
    }

    [JSExport]
    public static void Restore(string id, string metadata)
    {
        var items = System.Text.Json.JsonSerializer.Deserialize<string[][]>(metadata);
        if (items == null || items.Length > 64) return;
        foreach (var m in items)
            if (m.Length == 4) songs.Add(new Song(m[0],m[1],m[2],id,m[3]));
    }

    [JSExport]
    public static void Register(int id, string title, string artist, string version, int diff)
    {
        online.Add(new Song(title,artist,version,"online","",id,diff));
    }

    [JSExport]
    public static void OpenOnline(int setId, int diffId)
    {
        int i = online.FindIndex(x=>x.SetId == setId && (diffId == 0 || diffId == x.DiffId));
        if (i < 0) return;
        selected = i;
        Go(() => { Browse(); if (diffId > 0) Choose(); });
    }

    [JSExport]
    public static byte[] ExtractAudio(byte[] package)
    {
        active.Map ??= Song.Import(active.Source,package).First(m=>m.File == active.File).Map;
        return active.Audio(package);
    }

    private static void Choose()
    {
        if (Library.Count == 0) return;
        active = Library[selected];
        browsing = mode == Mode.Browse;
        Begin();
    }

    private static void Begin()
    {
        CloseSession();
        Clear(Mode.Loading);
        screen.Add(Label("loading  /  " + Abbreviate(active.Title,36),28,0,0,Anchor.Centre));
        Command("load",$"{++loadSerial},{active.Source},{active.SetId},{active.DiffId}");
    }

    [JSExport]
    public static bool Ready(int serial, string osu)
    {
        if (mode != Mode.Loading || serial != loadSerial) return false;
        if (active == Song.Practice) active.Map = Song.Tutorial();
        else if (active.Source == "online") active.Map = Song.Read("online","",osu).Map;
        engine = CreateEngine(active.Map!);
        engine.SetPlayStart(0);
        performance = new Performance(engine,enabled.ToArray());
        heldKey = "";
        lastHold = -1;
        Clear(Mode.Play);
        songClock.CurrentTime = 0;
        songClock.IsRunning = true;
        wpm = new SteadyWpmReadout();
        screen.Add(Fill(TypeBeatStyle.Background));
        screen.Add(artwork = Backdrop(cover,.18f));
        stage = new LyricStage(engine) { Clock = new FramedClock(songClock) };
        screen.Add(stage);
        screen.Add(score = Label("00000000",35,-28,18,Anchor.TopRight));
        screen.Add(accuracy = Label("100.00%",24,-28,60,Anchor.TopRight));
        screen.Add(speed = Label("0 wpm",21,-28,94,Anchor.TopRight,muted));
        screen.Add(combo = Label("0x",44,28,-24,Anchor.BottomLeft,lime,FontWeight.Bold));
        screen.Add(Label(Abbreviate(active.Title,42),22,26,25,colour:muted));
        screen.Add(skip = Label("",20,-30,-28,Anchor.BottomRight,lime));
        screen.Add(Button("pause",OsuIcon.Settings,Pause,25,68,background:"454955",width:132));
        return true;
    }

    [JSExport]
    public static void Failed(int serial)
    {
        if (mode == Mode.Loading && serial == loadSerial) Go(Return);
    }

    private static void Tick(double ms)
    {
        songClock.CurrentTime = Math.Max(0,ms+offset);
        engine.Update(songClock.CurrentTime);
        score.Text = performance.Live.TotalScore.Value.ToString("D8");
        accuracy.Text = $"{performance.Live.Accuracy.Value:P2}";
        speed.Text = $"{wpm.Read(engine.LiveRollingWpm,engine.ElapsedRealTimeMs):0} wpm";
        combo.Text = $"{performance.Live.Combo.Value}x";
        skip.Text = CanSkip(ms) ? "Tab   skip intro" : "";
        if (engine.IsFinished || ms > engine.Beatmap.LastLineEnd + 1000) Results();
    }

    private static bool CanSkip(double ms) => engine.Beatmap.FirstLineStart - ms > 4500;

    [JSExport]
    public static void Blur()
    {
        if (mode == Mode.Play) Pause();
    }

    private static void Pause()
    {
        if (mode != Mode.Play) return;
        mode = Mode.Pause;
        Command("pause");
        songClock.IsRunning = false;
        if (heldKey.Length != 0) Release(songClock.CurrentTime);
        heldKey = "";
        var overlay = new Container { RelativeSizeAxes = Axes.Both };
        overlay.Add(Fill(Colour4.FromHex("10121bea")));
        overlay.Add(Label("paused",52,0,-135,Anchor.Centre,weight:FontWeight.Bold));
        overlay.Add(Button("resume",OsuIcon.Play,Resume,0,-35,Anchor.Centre,"6644cc",220));
        overlay.Add(Button("retry",OsuIcon.Logo,Begin,0,31,Anchor.Centre,width:220));
        overlay.Add(Button("back",OsuIcon.PrevCircle,Return,0,97,Anchor.Centre,"333a5e",220));
        screen.Add(overlay);
    }

    private static void Resume()
    {
        screen.Remove(screen.Children.Last(),true);
        mode = Mode.Play;
        songClock.IsRunning = true;
        Command("resume");
    }

    private static void Results()
    {
        Command("stop");
        var summary = engine.BuildResults();
        var result = performance.Score();
        CloseSession();
        Panel(Mode.Results,"results",Return);
        screen.Add(Label(Abbreviate(summary.Title,35),43,0,-184,Anchor.Centre,weight:FontWeight.Bold));
        screen.Add(Label(Abbreviate(summary.Artist,48),24,0,-132,Anchor.Centre,muted));
        screen.Add(Label($"{result.Accuracy:P2}",84,0,-27,Anchor.Centre,lime,FontWeight.Bold));
        screen.Add(Label($"{result.MaxCombo}x max combo      {result.Mistypes} mistypes      {summary.SyncPercent:0.0}% sync",26,0,64,Anchor.Centre));
        screen.Add(Label($"{result.Rank}    /    {result.TotalScore:N0}",26,0,105,Anchor.Centre,lime));
        screen.Add(Button("retry",OsuIcon.Logo,Begin,-100,195,Anchor.Centre,"6644cc"));
        screen.Add(Button("back",OsuIcon.PrevCircle,Return,100,195,Anchor.Centre,"333a5e"));
        Command("result",$"{active.Source},{active.SetId},{active.DiffId},{result.Accuracy:R},{result.MaxCombo}");
    }

    private static void CloseSession()
    {
        performance?.Dispose();
        if (active != Song.Practice) active.Map = null;
        performance = null!;
        stage = null!;
        engine = null!;
    }

    private static void Return()
    {
        Command("stop");
        CloseSession();
        if (browsing) Browse(); else Select();
    }

    [JSExport]
    public static void Scroll(int delta)
    {
        if (mode is Mode.Browse or Mode.Select) Turn(delta);
    }

    [JSExport]
    public static void Composition(string value, bool commit, double ms)
    {
        if (mode != Mode.Play) return;
        stage.SetImeComposition(commit ? "" : value);
        if (commit) foreach (var ch in value) Press(ch,Math.Max(0,ms+offset));
    }

    private static void Press(char key, double time)
    {
        performance.Record(time,key);
        engine.ProcessKey(key,time);
    }

    private static void Release(double time)
    {
        performance.Record(time,TypeBeatReplayFrame.RELEASE);
        engine.ProcessRelease(time);
    }

    private static void HandleKey(string code,string text,bool down,double ms)
    {
        if (mode == Mode.Play)
        {
            double time = Math.Max(0,ms+offset);
            if (!down)
            {
                if (heldKey == code) { Release(time); heldKey = ""; }
                return;
            }
            switch (code)
            {
                case "Escape": Go(Pause); break;
                case "Backspace": performance.Record(time,TypeBeatReplayFrame.BACKSPACE); engine.ProcessBackspace(); break;
                case "Enter": performance.Record(time,TypeBeatReplayFrame.ENTER); engine.ProcessEnter(time); break;
                case "Tab" when CanSkip(ms): Command("seek",((int)engine.Beatmap.FirstLineStart - 2500).ToString()); break;
                default:
                    if (text.Length == 1)
                    {
                        engine.Update(time);
                        Press(text[0],time);
                        if (engine.ActiveHold is { } h && (h.CellIndex != lastHold || heldKey == ""))
                        {
                            lastHold = h.CellIndex;
                            heldKey = code;
                        }
                    }
                    break;
            }
            return;
        }
        if (!down) return;
        if (code == "Escape")
        {
            if (mode == Mode.Pause) Go(Resume);
            else if (mode == Mode.Mods) Go(BackFromMods);
            else if (mode is Mode.Results or Mode.Loading) Go(Return);
            else Go(Home);
        }
        else if (mode is Mode.Select or Mode.Browse)
        {
            if (code is "ArrowRight" or "ArrowDown") Turn(1);
            if (code is "ArrowLeft" or "ArrowUp") Turn(-1);
            if (code == "Enter") Go(Choose);
            if (code == "KeyM") Go(Mods);
            if (code == "KeyI") Command("import");
        }
        else if (mode is Mode.Pause or Mode.Results)
        {
            if (code == "KeyR") Go(Begin);
            if (code == "Enter") Go(mode == Mode.Pause ? Resume : Return);
        }
    }
}
