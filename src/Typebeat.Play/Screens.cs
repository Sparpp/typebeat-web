using System.Runtime.InteropServices.JavaScript;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osuTK;
using typebeat.Game.Graphics;
using typebeat.Game.Graphics.Sprites;
using typebeat.Game.Screens.Menu;
using typebeat.Game.Screens.Select;

public static partial class Player
{
    private enum Mode { Home, Select, Browse, Loading, Settings, Mods, Play, Pause, Results, Message }
    private static Mode mode;
    private static Container home = null!, screen = null!;
    private static Action? pending;
    private static readonly List<Song> songs = [Song.Practice];
    private static readonly List<Song> online = [];
    private static int selected;
    private static int volume = 60, offset;

    private static OsuSpriteText? heading, subheading;
    private static readonly Colour4 lime = Colour4.FromHex("def766");
    private static readonly Colour4 muted = Colour4.FromHex("b4b8cc");

    [JSImport("command", "client")]
    private static partial void Send(string command, string argument);
    private static void Command(string name, string value = "") => Send(name,value);
    private static void Go(Action action) => pending = action;
    private static void Sound(string name) => Command("sound",name);

    [JSExport]
    public static byte[] Sample(string name)
    {
        using var stream = resources.GetManifestResourceStream($"typebeat.Game.Resources.Samples.Menu.{name}.wav");
        if (stream == null) return [];
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static OsuSpriteText Label(string text, float size, float x, float y, Anchor anchor = Anchor.TopLeft,
        Colour4? colour = null, FontWeight weight = FontWeight.Regular) => new()
    {
        Text = text, Font = OsuFont.GetFont(size:size, weight:weight),
        Anchor = anchor, Origin = anchor, Position = new Vector2(x,y), Colour = colour ?? Colour4.White
    };

    private static Box Fill(Colour4 colour) => new() { RelativeSizeAxes = Axes.Both, Colour = colour };

    private sealed partial class Control : ClickableContainer
    {
        protected override bool OnHover(HoverEvent e)
        {
            Sound("button-hover");
            this.FadeColour(Colour4.White,100);
            return true;
        }

        protected override void OnHoverLost(HoverLostEvent e) => this.FadeColour(Colour4.FromHex("d9d9df"),120);
    }

    private static Control Button(string text, IconUsage icon, Action action, float x, float y,
        Anchor anchor = Anchor.TopLeft, string background = "443985", float width = 174)
    {
        var button = new Control
        {
            Anchor = anchor, Origin = anchor, Position = new Vector2(x,y), Size = new Vector2(width,52),
            Colour = Colour4.FromHex("d9d9df"), Masking = true, CornerRadius = 7,
            Children = [
                Fill(Colour4.FromHex(background)),
                new SpriteIcon { Icon = icon, Anchor = Anchor.CentreLeft, Origin = Anchor.CentreLeft, X = 16, Size = new Vector2(24) },
                Label(text,21,16,0,Anchor.Centre,weight:FontWeight.SemiBold)
            ],
            Action = () => { Sound("button-default-select"); Go(action); }
        };
        return button;
    }

    private static void Clear(Mode next)
    {
        mode = next;
        home.Alpha = next == Mode.Home ? 1 : 0;
        artwork = null;
        screen.Clear();
        screen.Alpha = 1;
        heading = subheading = null;
    }

    private static void Home()
    {
        Clear(Mode.Home);
        buttons.State = ButtonSystemState.TopLevel;
    }

    private static void Panel(Mode next, string title, Action back)
    {
        Clear(next);
        screen.Add(Fill(Colour4.FromHex("191d29")));
        if (next is Mode.Select or Mode.Browse or Mode.Results or Mode.Mods)
            screen.Add(artwork = Backdrop(cover,.23f));
        screen.Add(new Container { RelativeSizeAxes = Axes.X, Height = 82, Child = Fill(Colour4.FromHex("121520")) });
        screen.Add(Button("back",OsuIcon.PrevCircle,back,24,15,background:"333a5e",width:138));
        screen.Add(Label(title,34,188,22,weight:FontWeight.Bold));
    }

    private static List<Song> Library => mode == Mode.Browse ? online : songs;

    private static void Select() => LibraryScreen(false);
    private static void Browse() => LibraryScreen(true);
    private static void LibraryScreen(bool browse)
    {
        Panel(browse ? Mode.Browse : Mode.Select,browse ? "browse" : "solo",Home);
        screen.Add(Button("import",OsuIcon.Beatmap,()=>Command("import"),-24,15,Anchor.TopRight,"6a8c27",154));
        screen.Add(Button(browse ? "solo" : "browse",browse ? OsuIcon.Player : OsuIcon.Beatmap,
            browse ? Select : Browse,-191,15,Anchor.TopRight,"317fac",158));
        if (Library.Count == 0)
        {
            screen.Add(Label("No published songs on this server",30,0,-35,Anchor.Centre));
            screen.Add(Button("import .typb",OsuIcon.Beatmap,()=>Command("import"),0,36,Anchor.Centre,width:206));
            return;
        }

        selected = Math.Clamp(selected,0,Library.Count-1);
        screen.Add(heading = Label("",48,0,156,Anchor.TopCentre,weight:FontWeight.Bold));
        screen.Add(subheading = Label("",26,0,218,Anchor.TopCentre,muted));
        screen.Add(Button("play",OsuIcon.Play,Choose,0,303,Anchor.TopCentre,"6644cc",206));
        screen.Add(Button("previous",OsuIcon.LeftCircle,()=>Turn(-1),-218,303,Anchor.TopCentre,"333a5e"));
        screen.Add(Button("next",OsuIcon.RightCircle,()=>Turn(1),218,303,Anchor.TopCentre,"333a5e"));
        screen.Add(Label("←  →   select       Enter   play       M   mods       Esc   back",18,0,409,Anchor.TopCentre,muted));
        screen.Add(Button(ModNames,OsuIcon.ModNoMod,Mods,0,484,Anchor.TopCentre,"39304e",224));
        screen.Add(new Hand());
        UpdateSelection();
    }

    private static void UpdateSelection()
    {
        var song = Library[selected];
        RequestCover(song);
        heading!.Text = Abbreviate(song.Title,34);
        subheading!.Text = Abbreviate(song.Artist,42) + "    /    " + Abbreviate(song.Version,32);
    }

    private static string Abbreviate(string value, int length) => value.Length <= length ? value : value[..(length-1)] + "…";
    private static void Turn(int delta)
    {
        if (Library.Count == 0) return;
        selected = (selected + delta + Library.Count) % Library.Count;
        UpdateSelection();
    }

    private sealed partial class Hand : Container
    {
        private readonly Dictionary<int,Card> cards = [];
        private float centre = selected;
        public Hand() => RelativeSizeAxes = Axes.Both;
        protected override void Update()
        {
            base.Update();
            centre += (selected-centre) * (1 - MathF.Pow(.5f,(float)(Time.Elapsed/HandGeometry.TURN_HALF_TIME)));
            if (Math.Abs(centre-selected)>10) centre = selected;
            int middle = (int)Math.Round(centre);
            foreach (var index in cards.Keys.Where(i=> Math.Abs(i-middle)>7).ToArray())
            {
                Remove(cards[index],true);
                cards.Remove(index);
            }
            for (int i = Math.Max(0,middle-7); i <= Math.Min(Library.Count-1,middle+7); i++)
            {
                if (!cards.TryGetValue(i,out var card))
                {
                    cards[i] = card = new Card(i,Library[i]);
                    Add(card);
                }
                card.Selected.Value = i == selected;
                float lift = i == selected ? HandGeometry.SELECTED_LIFT : card.IsHovered ? HandGeometry.HOVER_LIFT : 0;
                card.PlaceOnArc(i-centre,lift,0,HandGeometry.TURN_HALF_TIME,Time.Elapsed,DrawSize);
                ChangeChildDepth(card,Math.Abs(i-centre));
            }
        }
    }

    private sealed partial class Card : HandCard
    {
        private readonly int index;
        private readonly Sprite picture;
        private readonly string key;
        public override MenuItem[]? ContextMenuItems => null;
        public Card(int index, Song song)
        {
            this.index = index;
            key = Key(song);
            Content.AddRange([
                Fill(Colour4.FromHex(new[]{"493897","215e79","733957","435272"}[index%4])),
                picture = Backdrop(null,.8f),
                CreateScrim(),
                new Container
                {
                    RelativeSizeAxes = Axes.Both, Padding = new MarginPadding(14),
                    Children = [
                        new HandCardTitle(OsuFont.Style.Heading1) { Text = Abbreviate(song.Title,35) },
                        Label(Abbreviate(song.Artist,19),17,0,58,colour:muted),
                        Label(Abbreviate(song.Version,21),17,0,88,colour:lime),
                        new SpriteIcon { Icon = OsuIcon.Beatmap, Size = new Vector2(32), Y = 122 }
                    ]
                }
            ]);
        }
        protected override void Update()
        {
            base.Update();
            var expected = key == coverKey ? cover : null;
            if (picture.Texture != expected) picture.Texture = expected;
        }

        protected override bool OnClick(ClickEvent e)
        {
            if (selected == index) Go(Choose);
            else Turn(index - selected);
            return true;
        }
    }

    private static void Settings()
    {
        Panel(Mode.Settings,"settings",Home);
        screen.Add(Label("Master volume",26,-240,-135,Anchor.Centre));
        screen.Add(Label(volume + "%",25,0,-135,Anchor.Centre,lime));
        screen.Add(Button("lower",OsuIcon.Prev,()=>ChangeVolume(-10),160,-135,Anchor.Centre,width:142));
        screen.Add(Button("raise",OsuIcon.Next,()=>ChangeVolume(10),320,-135,Anchor.Centre,width:142));
        screen.Add(Label("Audio offset",26,-240,-55,Anchor.Centre));
        screen.Add(Label(offset + " ms",25,0,-55,Anchor.Centre,lime));
        screen.Add(Button("−10 ms",OsuIcon.Prev,()=>ChangeOffset(-10),160,-55,Anchor.Centre,width:142));
        screen.Add(Button("+10 ms",OsuIcon.Next,()=>ChangeOffset(10),320,-55,Anchor.Centre,width:142));
        screen.Add(Label("Browser player",26,-240,25,Anchor.Centre));
        screen.Add(Button("classic",OsuIcon.Logo,()=>Command("classic"),0,25,Anchor.Centre));
        screen.Add(Button("fullscreen",OsuIcon.Logo,()=>Command("fullscreen"),-240,115,Anchor.Centre));
    }

    private static void ChangeVolume(int by) { volume = Math.Clamp(volume+by,0,100); SaveSettings(); }
    private static void ChangeOffset(int by) { offset = Math.Clamp(offset+by,-500,500); SaveSettings(); }
    private static void SaveSettings()
    {
        Command("settings",$"{volume},{offset}");
        Settings();
    }

    [JSExport]
    public static void Configure(int level, int latency)
    {
        volume = Math.Clamp(level,0,100);
        offset = Math.Clamp(latency,-500,500);

    }

    private static void Multiplayer()
    {
        Panel(Mode.Message,"multi",Home);
        screen.Add(Label("Online rooms currently require the desktop client.",25,0,-40,Anchor.Centre));
        screen.Add(Button("download", OsuIcon.Logo,()=>Command("download"),0,35,Anchor.Centre));
    }
}
