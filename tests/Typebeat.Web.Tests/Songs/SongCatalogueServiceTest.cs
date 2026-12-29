using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Typebeat.Web.Songs;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Songs;

/// <summary>The outside song list kept up to date (<see cref="SongCatalogueService"/>), against a made-up web address.</summary>
[TestFixture]
public class SongCatalogueServiceTest
{
    private const long gib = 1L << 30;

    private string folder = null!;
    private Publisher publisher = null!;

    [SetUp]
    public void SetUp()
    {
        folder = Path.Combine(TestContext.CurrentContext.WorkDirectory, "song-list-" + Guid.NewGuid().ToString("N"));
        publisher = new Publisher();
    }

    [TearDown]
    public void TearDown()
    {
        publisher.Dispose();

        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    private SongCatalogueService service(long freeBytes = 50 * gib) => new(
        new SongCatalogueOptions(folder, new Uri("https://example.com/lists/")),
        new DiskGuard(new DiskGuardOptions(10 * gib, 5 * gib, 2 * gib, TimeSpan.Zero, "/data", null), _ => (75 * gib, freeBytes)),
        publisher, NullLogger<SongCatalogueService>.Instance);

    [Test]
    public async Task ThePublishedList_IsFetchedOnce_AndAgainWhenItChanges()
    {
        var songs = service();
        publisher.Publish("\"one\"", "Neon Nights");

        Assert.That(await songs.UpdateAsync(), Is.True);
        Assert.That(titles(songs), Is.EqualTo(new[] { "Neon Nights" }));
        Assert.That(publisher.LastPath, Is.EqualTo("/lists/songs-v1.bin.gz"));

        var first = songs.Current;
        Assert.That(await songs.UpdateAsync(), Is.True);
        Assert.That(songs.Current, Is.SameAs(first), "nothing new was published");

        publisher.Publish("\"two\"", "Paper Boats");
        Assert.That(await songs.UpdateAsync(), Is.True);
        Assert.That(titles(songs), Is.EqualTo(new[] { "Paper Boats" }));
        Assert.That(Directory.GetFiles(folder).Select(Path.GetFileName), Is.EquivalentTo(new[] { "songs-v1.bin", "songs-v1.bin.etag" }));
    }

    [Test]
    public async Task ADownloadThatIsNotAWholeList_LeavesTheOneInUse()
    {
        var songs = service();
        publisher.Publish("\"one\"", "Neon Nights");
        await songs.UpdateAsync();
        var first = songs.Current;

        publisher.Break("\"two\"");

        Assert.Multiple(async () =>
        {
            Assert.That(await songs.UpdateAsync(), Is.False);
            Assert.That(songs.Current, Is.SameAs(first));
            Assert.That(titles(songs), Is.EqualTo(new[] { "Neon Nights" }));
            Assert.That(File.Exists(Path.Combine(folder, "songs-v1.bin.partial")), Is.False);
        });
    }

    [Test]
    public async Task NothingIsFetched_WhileTheDiskIsNearlyFull()
    {
        var songs = service(freeBytes: 6 * gib);
        publisher.Publish("\"one\"", "Neon Nights");

        Assert.Multiple(async () =>
        {
            Assert.That(await songs.UpdateAsync(), Is.False);
            Assert.That(songs.Current, Is.Null);
            Assert.That(publisher.LastPath, Is.Null);
        });
    }

    [Test]
    public async Task TheListHere_IsOpenedAtStart()
    {
        publisher.Publish("\"one\"", "Neon Nights");
        await service().UpdateAsync();

        var restarted = new SongCatalogueService(new SongCatalogueOptions(folder, null), null!, null!, NullLogger<SongCatalogueService>.Instance);
        await restarted.StartAsync(CancellationToken.None);
        await restarted.ExecuteTask!;

        Assert.That(titles(restarted), Is.EqualTo(new[] { "Neon Nights" }));
    }

    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("http://example.com/lists", null)]
    [TestCase("https://example.com/lists", "https://example.com/lists/")]
    [TestCase("https://example.com/lists/", "https://example.com/lists/")]
    public void OnlyAnHttpsAddressIsUsed(string? configured, string? source)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([new(SongCatalogueOptions.SourceKey, configured)]).Build();

        Assert.That(SongCatalogueOptions.FromConfiguration(config).Source?.AbsoluteUri, Is.EqualTo(source));
    }

    private static string[] titles(SongCatalogueService songs) => songs.Current!.Search("Synth Rider", 10).Select(s => s.Name).ToArray();

    /// <summary>Answers as a file host does, with a tag for each file it has had.</summary>
    private sealed class Publisher : HttpMessageHandler, IHttpClientFactory
    {
        private byte[] file = [];
        private EntityTagHeaderValue? tag;

        public string? LastPath { get; private set; }

        public void Publish(string tag, string title)
        {
            string path = SmallSongList.Write(SmallSongList.NewPath(), [new(title, "Synth Rider")]);
            set(tag, File.ReadAllBytes(path));
            File.Delete(path);
        }

        public void Break(string tag) => set(tag, new byte[5000]);

        private void set(string tag, byte[] content)
        {
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest))
                gzip.Write(content);

            file = packed.ToArray();
            this.tag = new EntityTagHeaderValue(tag);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastPath = request.RequestUri!.AbsolutePath;

            if (request.Headers.IfNoneMatch.Contains(tag!))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file), Headers = { ETag = tag } });
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    }
}
