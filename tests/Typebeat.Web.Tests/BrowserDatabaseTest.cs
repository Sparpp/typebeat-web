using Realms;

namespace Typebeat.Web.Tests;

/// <summary>
/// The browser game's stand-in for Realm (src/Typebeat.Realm), held to what the game relies on in the real one. The models
/// are shaped as the game's are once prepare.py has given their lists and backlinks a body.
/// </summary>
[NonParallelizable]
public class BrowserDatabaseTest
{
    private string path = null!;
    private Realm realm = null!;
    private Frames frames = null!;
    private SynchronizationContext? before;
    private readonly List<IDisposable> subscriptions = [];

    [SetUp]
    public void SetUp()
    {
        before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(frames = new Frames());
        path = Path.Combine(Path.GetTempPath(), $"typebeat-{Guid.NewGuid():N}.realm");
        realm = Realm.GetInstance(path);
    }

    [TearDown]
    public void TearDown()
    {
        subscriptions.ForEach(s => s.Dispose());
        subscriptions.Clear();
        frames.Run();
        BrowserStore.Flush(path);
        realm.Dispose();
        Realm.DeleteRealm(new RealmConfiguration(path));
        File.Delete(path);
        SynchronizationContext.SetSynchronizationContext(before);
    }

    /// <summary>Leaves the page and opens it again.</summary>
    private void reload()
    {
        BrowserStore.Flush(path);
        Realm.DeleteRealm(new RealmConfiguration(path));
        realm = Realm.GetInstance(path);
    }

    private MapSet addSet(string name, params string[] maps)
    {
        var set = new MapSet { Name = name };

        foreach (string map in maps)
            set.Maps.Add(new Map { Name = map, Set = set, Title = new Title { Text = name } });

        realm.Write(() => realm.Add(set));
        frames.Run();
        return set;
    }

    // What the importer does with an archive that holds one picture under two names.
    [Test]
    public void TwoFilesWithTheSameContents_BothOutlastAReload()
    {
        realm.Write(() =>
        {
            var files = new[] { "blank-a.png", "blank-b.png" }.Select(name => new NamedFile { Name = name, File = new StoredFile { Hash = "same" } }).ToArray();

            foreach (var file in files)
                realm.Add(file.File!, true);

            var set = new MapSet { Name = "skin" };
            foreach (var file in files) set.Files.Add(file);
            realm.Add(set);
        });

        var stored = realm.All<StoredFile>().Single();
        Assert.That(realm.All<MapSet>().Single().Files.Select(f => f.File), Is.All.SameAs(stored));
        Assert.That(stored.Usages.Count(), Is.EqualTo(2));

        reload();
        Assert.That(realm.All<MapSet>().Single().Files.Select(f => f.Name), Is.EqualTo(new[] { "blank-a.png", "blank-b.png" }));
    }

    // The game's start-up cleanup (RealmAccess.cleanupPendingDeletions).
    [TestCase("only")]
    [TestCase("easy", "hard", "insane")]
    public void ASetCanBeRemovedWhileGoingThroughItsMaps(params string[] maps)
    {
        addSet("kept", "other");
        var set = addSet("deleted", maps);

        realm.Write(() =>
        {
            foreach (var map in set.Maps)
            {
                realm.Remove(map.Title!);
                realm.Remove(map);
            }

            realm.Remove(set);
        });

        Assert.That(realm.All<MapSet>().Single().Name, Is.EqualTo("kept"));
        Assert.That(realm.All<Map>().Single().Name, Is.EqualTo("other"));
        Assert.That(realm.All<Title>().Count(), Is.EqualTo(1));
    }

    [Test]
    public void AWriteThatFailsLeavesTheLinksOfWhatItRemoved()
    {
        var set = addSet("set", "easy", "hard");
        var (easy, title) = (set.Maps[0], set.Maps[0].Title);
        realm.Write(() => set.Files.Add(new NamedFile { Name = "a", File = new StoredFile { Hash = "a" } }));
        var file = set.Files.Single();

        Assert.Throws<InvalidOperationException>(() => realm.Write(() =>
        {
            realm.Remove(file);
            realm.Remove(title!);
            realm.Remove(easy);
            realm.Remove(set);
            throw new InvalidOperationException();
        }));

        Assert.That(set.Maps.Select(m => m.Name), Is.EqualTo(new[] { "easy", "hard" }));
        Assert.That(set.Maps.Select(m => m.Set), Is.All.SameAs(set));
        Assert.That(easy.Title, Is.SameAs(title));
        Assert.That(set.Files.Single(), Is.SameAs(file));
        Assert.That(file.IsValid && title!.IsValid && easy.IsValid && set.IsValid);
    }

    // The game's lists of collections are in order of name, and follow the changes the way DrawableCollectionList does.
    [Test]
    public void AListFollowsWhatANewNameMoves()
    {
        var random = new Random(1);
        var sets = Enumerable.Range(0, 8).Select(i => addSet(((char)('b' + i * 3)).ToString())).ToArray();
        var shown = new List<string>();

        subscriptions.Add(realm.All<MapSet>().OrderBy(s => s.Name).SubscribeForNotifications((all, changes) =>
        {
            if (changes == null)
            {
                shown.AddRange(all.Select(s => s.Name));
                return;
            }

            foreach (int i in changes.DeletedIndices.OrderDescending()) shown.RemoveAt(i);
            foreach (int i in changes.InsertedIndices) shown.Insert(i, all[i].Name);
            foreach (int i in changes.NewModifiedIndices) shown[i] = all[i].Name;
        }));
        frames.Run();

        void rename(params (MapSet Set, string Name)[] names)
        {
            realm.Write(() =>
            {
                foreach (var (set, name) in names) set.Name = name;
            });
            frames.Run();
            Assert.That(shown, Is.EqualTo(realm.All<MapSet>().AsEnumerable().Select(s => s.Name).Order()));
        }

        rename((sets[0], "zz"));
        rename((sets[0], "a"));
        rename((sets[3], sets[3].Name + "2"));

        for (int i = 0; i < 50; i++)
            rename(sets.Where(_ => random.Next(3) == 0).Select(s => (s, $"{(char)random.Next('a', 'z')}{i}")).ToArray());
    }

    [Test]
    public void ASetIsReportedWhenOneOfItsMapsChanges()
    {
        addSet("other", "map");
        var set = addSet("set", "easy", "hard");
        var modified = new List<int>();

        subscriptions.Add(realm.All<MapSet>().SubscribeForNotifications((_, changes) => modified.AddRange(changes?.NewModifiedIndices ?? [])));
        frames.Run();

        realm.Write(() => set.Maps[1].Hidden = true);
        frames.Run();
        Assert.That(modified, Is.EqualTo(new[] { 1 }));

        realm.Write(() => set.Maps[0].Settings.Offset = 5);
        frames.Run();
        Assert.That(modified, Is.EqualTo(new[] { 1, 1 }));

        realm.Write(() => set.Maps[0].Title!.Text = "new");
        frames.Run();
        Assert.That(modified, Is.EqualTo(new[] { 1, 1, 1 }));

        realm.Write(() => { });
        frames.Run();
        Assert.That(modified, Has.Count.EqualTo(3));
    }

    [Test]
    public void AListenerHearsOfAPropertyOnceAWriteIsDelivered()
    {
        var settings = addSet("set", "map").Maps[0].Settings;
        var heard = new List<string?>();
        void listen(object? _, System.ComponentModel.PropertyChangedEventArgs e) => heard.Add($"{e.PropertyName} {settings.Offset}");

        settings.PropertyChanged += listen;
        realm.Write(() => settings.Offset = 12);
        Assert.That(heard, Is.Empty);

        frames.Run();
        Assert.That(heard, Is.EqualTo(new[] { "Offset 12" }));

        realm.Write(() => settings.Offset = 12);
        frames.Run();
        settings.PropertyChanged -= listen;
        realm.Write(() => settings.Offset = 13);
        frames.Run();
        Assert.That(heard, Has.Count.EqualTo(1));
    }

    // The game's cleanup of files that nothing uses any more (RealmFileStore.Cleanup).
    [Test]
    public void FilesThatNothingUsesAreFoundAndRemoved()
    {
        var set = addSet("set");

        realm.Write(() =>
        {
            foreach (string hash in new[] { "a", "b", "c", "d" })
            {
                var file = realm.Add(new StoredFile { Hash = hash });
                if (hash is "a" or "c") set.Files.Add(new NamedFile { Name = hash, File = file });
            }

            // Asked in the same write, which the answers follow.
            Assert.That(unused(), Is.EqualTo(new[] { "b", "d" }));
            set.Files.RemoveAt(0);
            Assert.That(unused(), Is.EqualTo(new[] { "a", "b", "d" }));

            foreach (var file in realm.All<StoredFile>().Filter("Usages.@count = 0"))
                realm.Remove(file);
        });

        Assert.That(realm.All<StoredFile>().Single().Hash, Is.EqualTo("c"));

        string[] unused() => realm.All<StoredFile>().Filter("Usages.@count = 0").AsEnumerable().Select(f => f.Hash).ToArray();
    }

    public class StoredFile : RealmObject
    {
        [PrimaryKey]
        public string Hash { get; set; } = string.Empty;

        [Backlink(nameof(NamedFile.File))]
        public IQueryable<NamedFile> Usages => GetBacklinks<NamedFile>(nameof(Usages));
    }

    public class NamedFile : EmbeddedObject
    {
        public string Name { get; set; } = string.Empty;
        public StoredFile? File { get; set; }
    }

    public class MapSet : RealmObject
    {
        [PrimaryKey]
        public Guid ID { get; set; } = Guid.NewGuid();

        public string Name { get; set; } = string.Empty;
        public IList<Map> Maps { get; } = new List<Map>();
        public IList<NamedFile> Files { get; } = new List<NamedFile>();
    }

    public class Map : RealmObject
    {
        [PrimaryKey]
        public Guid ID { get; set; } = Guid.NewGuid();

        public string Name { get; set; } = string.Empty;
        public bool Hidden { get; set; }
        public Title? Title { get; set; }
        public Settings Settings { get; set; } = new Settings();
        public MapSet? Set { get; set; }
    }

    public class Title : RealmObject
    {
        public string Text { get; set; } = string.Empty;
    }

    public class Settings : EmbeddedObject
    {
        public double Offset { get; set; }
    }

    /// <summary>Holds what is posted to the update thread until the next frame.</summary>
    private sealed class Frames : SynchronizationContext
    {
        private readonly Queue<Action> posted = new Queue<Action>();

        public override void Post(SendOrPostCallback d, object? state) => posted.Enqueue(() => d(state));

        public void Run()
        {
            while (posted.TryDequeue(out var action)) action();
        }
    }
}
