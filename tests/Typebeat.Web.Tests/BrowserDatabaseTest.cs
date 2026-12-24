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
