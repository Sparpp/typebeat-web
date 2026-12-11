using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Ops;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests;

/// <summary>
/// The stored files kept in a private bucket as well (backlog 531): when that is switched on, what
/// reads and writes do with it, the mirror that fills it, and what may then be evicted from the
/// disk. All against <see cref="FakeBlobBucket"/>; nothing here talks to R2.
/// </summary>
[TestFixture]
[NonParallelizable]
public class MirroredFileStoreTest
{
    private const long gib = 1024L * 1024 * 1024;
    private const int mib = 1024 * 1024;

    private static readonly string database_name = TestDatabase.NameFor("typebeat_blobtests");

    private static readonly string connection_string = TestDatabase.ConnectionStringFor(database_name);

    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;
    private long ownerId;

    private string fileRoot = null!;
    private LocalFileStore local = null!;
    private FakeBlobBucket bucket = null!;
    private BlobMirrorState state = null!;
    private MirroredFileStore store = null!;
    private BlobMirror mirror = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await TestDatabase.RecreateAsync(database_name);
        await Db.EnsureExtensionsAsync(connection_string);

        dataSource = NpgsqlDataSource.Create(connection_string);
        db = new Db(dataSource);
        await db.MigrateAsync(NullLogger.Instance);

        await using var conn = await db.OpenAsync();
        ownerId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES ('blob owner', 'blob.owner@example.com', 'x', 'US') RETURNING id");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (dataSource != null)
            await dataSource.DisposeAsync();

        await TestDatabase.DropAsync(database_name);
    }

    [SetUp]
    public void SetUp()
    {
        fileRoot = Path.Combine(Path.GetTempPath(), "typebeat-blobs-" + Guid.NewGuid().ToString("N"));
        local = new LocalFileStore(fileRoot);
        bucket = new FakeBlobBucket();
        state = new BlobMirrorState();
        store = new MirroredFileStore(local, bucket, state);
        mirror = new BlobMirror(local, bucket, state, new StartupSweepGate(), NullLogger<BlobMirror>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        mirror.Dispose();
        Directory.Delete(fileRoot, recursive: true);
    }

    // ---------------------------------------------------------------------------------------------
    // Switching it on.
    // ---------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, string?> configured = new()
    {
        [BlobBucketOptions.EndpointKey] = "https://account.r2.example.test",
        [BlobBucketOptions.BucketKey] = "stored-files",
        [BlobBucketOptions.AccessKeyIdKey] = "the-access-key",
        [BlobBucketOptions.SecretAccessKeyKey] = "the-secret",
    };

    private static IEnumerable<TestCaseData> configurations()
    {
        yield return new TestCaseData(new Dictionary<string, string?>(), false).SetArgDisplayNames("nothing set");
        yield return new TestCaseData(configured.ToDictionary(c => c.Key, _ => (string?)""), false).SetArgDisplayNames("all empty");
        yield return new TestCaseData(configured, true).SetArgDisplayNames("all four set");

        foreach (string key in configured.Keys)
            yield return new TestCaseData(new Dictionary<string, string?>(configured) { [key] = " " }, false).SetArgDisplayNames("no " + key);

        yield return new TestCaseData(new Dictionary<string, string?>(configured) { [BlobBucketOptions.EndpointKey] = "account.r2.example.test" }, false)
            .SetArgDisplayNames("an endpoint that is not a URL");
        yield return new TestCaseData(new Dictionary<string, string?>(configured) { [PublicObjectStoreOptions.BucketKey] = "stored-files" }, false)
            .SetArgDisplayNames("the public bucket");
        yield return new TestCaseData(new Dictionary<string, string?>(configured) { [PublicObjectStoreOptions.BucketKey] = "downloads" }, true)
            .SetArgDisplayNames("another public bucket");
    }

    [TestCaseSource(nameof(configurations))]
    public void TheStoreIsPlainLocalFiles_UnlessAPrivateBucketIsConfigured(Dictionary<string, string?> values, bool mirrored)
    {
        var config = configWith(values);

        using var services = new ServiceCollection()
                             .AddLogging()
                             .AddSingleton<IConfiguration>(config)
                             .AddSingleton(new DiskGuard(DiskGuardOptions.FromConfiguration(config)))
                             .AddFileStore(config)
                             .BuildServiceProvider();

        var bucketInUse = services.GetRequiredService<IBlobBucket>();
        string described = FileStores.Describe(bucketInUse, config);

        Assert.Multiple(() =>
        {
            Assert.That(services.GetRequiredService<IFileStore>(), mirrored ? Is.TypeOf<MirroredFileStore>() : Is.SameAs(services.GetRequiredService<LocalFileStore>()));
            Assert.That(bucketInUse.Enabled, Is.EqualTo(mirrored));
            Assert.That(described, Does.Not.Contain("the-secret").And.Not.Contain("the-access-key"));
        });
    }

    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("0", null)]
    [TestCase("-3", null)]
    [TestCase("plenty", null)]
    [TestCase("4", 4 * gib)]
    public void NothingIsEvicted_UnlessACapIsSet(string? value, long? expected)
        => Assert.That(BlobCacheSweep.CapBytes(configWith(new() { [BlobCacheSweep.CapKey] = value })), Is.EqualTo(expected));

    // ---------------------------------------------------------------------------------------------
    // Writing.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task AnUpload_NeverWaitsForTheBucket()
    {
        bucket.Down = true;
        var (sha, content) = blob();

        bool first = await store.WriteBlobIfAbsentAsync(sha, new MemoryStream(content));
        bool again = await store.WriteBlobIfAbsentAsync(sha, new MemoryStream(content));

        Assert.Multiple(async () =>
        {
            Assert.That(first, Is.True);
            Assert.That(again, Is.False);
            Assert.That(await readAsync(sha), Is.EqualTo(content));
            Assert.That(bucket.Calls, Is.Zero, "the bucket was not even asked");
            Assert.That(state.PendingKeys(), Is.EqualTo(new[] { StoreKeys.Blob(sha) }));
        });
    }

    [Test]
    public async Task EverythingThatIsNotABlob_StaysLocal()
    {
        bucket.Down = true;

        await store.WriteObjectAsync("covers/1/1/card.jpg", new MemoryStream([1]));
        Assert.That(await store.ObjectExistsAsync("covers/1/1/card.jpg"), Is.True);

        await using (var cover = await store.OpenObjectReadAsync("covers/1/1/card.jpg"))
            Assert.That(cover, Is.Not.Null);

        await store.DeleteObjectAsync("covers/1/1/card.jpg");

        Assert.Multiple(async () =>
        {
            Assert.That(await store.OpenObjectReadAsync("covers/1/1/card.jpg"), Is.Null);
            Assert.That(bucket.Calls, Is.Zero);
            Assert.That(state.PendingKeys(), Is.Empty);
        });
    }

    // ---------------------------------------------------------------------------------------------
    // The mirror.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task TheMirror_UploadsWhatTheBucketLacks()
    {
        var (missing, missingContent) = await storedAsync();
        var (different, differentContent) = await storedAsync();
        var (present, _) = await storedAsync();
        bucket.Objects[StoreKeys.Blob(different)] = [0];
        bucket.Objects[StoreKeys.Blob(present)] = await File.ReadAllBytesAsync(path(present));

        // Neither of these is a blob.
        await local.WriteObjectAsync("files/notes.txt", new MemoryStream([1]));
        await local.WriteObjectAsync("covers/1/1/card.jpg", new MemoryStream([1]));

        Assert.That(state.Pending, Is.Null, "nobody has looked yet");

        Assert.That(await mirror.CheckAsync(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(state.PendingKeys(), Is.EquivalentTo(new[] { StoreKeys.Blob(missing), StoreKeys.Blob(different) }));
            Assert.That(state.Pending, Is.EqualTo(2));
            Assert.That(state.LastFullCheckAt, Is.Not.Null);
        });

        Assert.That(await mirror.UploadPendingAsync(), Is.True);
        Assert.That(await mirror.CheckAsync(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(bucket.Objects[StoreKeys.Blob(missing)], Is.EqualTo(missingContent));
            Assert.That(bucket.Objects[StoreKeys.Blob(different)], Is.EqualTo(differentContent));
            Assert.That(bucket.Objects, Has.Count.EqualTo(3));
            Assert.That(state.Pending, Is.Zero);
            Assert.That(state.Mirrored, Is.EqualTo(3));
        });
    }

    [Test]
    public async Task AnOutage_IsRetriedUntilItIsOver()
    {
        for (int i = 0; i < 10; i++)
            await writtenAsync();

        bucket.Down = true;

        Assert.That(await mirror.CheckAsync(), Is.False);
        Assert.That(await mirror.UploadPendingAsync(), Is.False);

        Assert.Multiple(() =>
        {
            Assert.That(bucket.Calls, Is.LessThan(10), "it stopped asking a bucket that is plainly down");
            Assert.That(state.PendingKeys(), Has.Count.EqualTo(10));
            Assert.That(state.LastError, Is.Not.Null);
        });

        bucket.Down = false;

        Assert.That(await mirror.CheckAsync(), Is.True);
        Assert.That(await mirror.UploadPendingAsync(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(bucket.Objects, Has.Count.EqualTo(10));
            Assert.That(state.Pending, Is.Zero);
        });
    }

    [Test]
    public async Task ADamagedLocalBlob_IsNeverUploaded_AndHoldsNothingElseUp()
    {
        // Far more of them than the mirror puts up with in a row, in among the good ones.
        for (int i = 0; i < 20; i++)
        {
            var (damaged, _) = await writtenAsync();
            await File.WriteAllBytesAsync(path(damaged), [1, 2, 3]);
        }

        var good = new List<string>();

        for (int i = 0; i < 5; i++)
            good.Add(StoreKeys.Blob((await writtenAsync()).Sha));

        for (int i = 0; i < 10; i++)
            await mirror.UploadPendingAsync();

        Assert.Multiple(() =>
        {
            Assert.That(bucket.Objects.Keys, Is.EquivalentTo(good));
            Assert.That(state.PendingKeys(), Has.Count.EqualTo(20));
        });
    }

    [Test]
    public async Task ALockedBucket_MayRefuseAnUpload()
    {
        bucket.Locked = true;

        var (stuck, _) = await writtenAsync();
        var (same, sameContent) = await writtenAsync();
        bucket.Objects[StoreKeys.Blob(stuck)] = [0];
        bucket.Objects[StoreKeys.Blob(same)] = sameContent;

        Assert.That(await mirror.UploadPendingAsync(), Is.False);

        Assert.Multiple(() =>
        {
            Assert.That(bucket.Objects[StoreKeys.Blob(stuck)], Is.EqualTo(new byte[] { 0 }));
            Assert.That(state.PendingKeys(), Is.EqualTo(new[] { StoreKeys.Blob(stuck) }), "a blob already there is not sent again, so not refused");
        });
    }

    [Test]
    public async Task Mirroring_DoesNotCountAsUse()
    {
        var (sha, _) = await writtenAsync();
        var old = DateTime.UtcNow.AddDays(-30);
        File.SetLastWriteTimeUtc(path(sha), old);

        await mirror.CheckAsync();
        await mirror.UploadPendingAsync();

        Assert.Multiple(() =>
        {
            Assert.That(bucket.Objects, Has.Count.EqualTo(1));
            Assert.That(File.GetLastWriteTimeUtc(path(sha)), Is.EqualTo(old).Within(TimeSpan.FromSeconds(2)));
        });
    }

    // ---------------------------------------------------------------------------------------------
    // Reading.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task AFileOnTheDisk_IsReadFromTheDisk()
    {
        var (sha, content) = await storedAsync();

        Assert.That(await readAsync(sha), Is.EqualTo(content));
        Assert.That(await store.BlobExistsAsync(sha), Is.True);
        Assert.That(bucket.Calls, Is.Zero);
    }

    [Test]
    public async Task AFileOnlyTheBucketHolds_IsFetchedOnce_AndKept()
    {
        var (sha, content) = blob();
        bucket.Objects[StoreKeys.Blob(sha)] = content;
        bucket.DownloadDelay = TimeSpan.FromMilliseconds(100);

        Assert.That(await store.BlobExistsAsync(sha), Is.True);

        byte[][] read = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await Task.Yield();
            return await readAsync(sha);
        }));

        Assert.Multiple(() =>
        {
            Assert.That(read, Is.All.EqualTo(content));
            Assert.That(bucket.Downloads, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(path(sha)), Is.EqualTo(content));
            Assert.That(state.PendingKeys(), Is.Empty, "it came from the bucket, so it is not new to it");
        });

        Assert.That(await readAsync(sha), Is.EqualTo(content));
        Assert.That(bucket.Downloads, Is.EqualTo(1));
    }

    [Test]
    public void DamagedBytesFromTheBucket_AreRefused()
    {
        var (sha, content) = blob();
        bucket.Objects[StoreKeys.Blob(sha)] = content[..^1];

        Assert.ThrowsAsync<BlobUnavailableException>(() => readAsync(sha));

        Assert.Multiple(() =>
        {
            Assert.That(path(sha), Does.Not.Exist);
            Assert.That(state.LastError, Is.Not.Null);
        });
    }

    [Test]
    public async Task AFileNeitherHolds_IsNotFound_AndAFailingBucketIsSomethingElse()
    {
        var (sha, _) = blob();

        Assert.ThrowsAsync<FileNotFoundException>(() => readAsync(sha));
        Assert.That(await store.BlobExistsAsync(sha), Is.False);

        bucket.Down = true;

        Assert.ThrowsAsync<BlobUnavailableException>(() => readAsync(sha));
        Assert.ThrowsAsync<BlobUnavailableException>(() => store.BlobExistsAsync(sha));
    }

    [Test]
    public async Task BelowTheDiskFloor_AFetchedFileIsNotKept()
    {
        var guard = new DiskGuard(new DiskGuardOptions(10 * gib, 5 * gib, 2 * gib, TimeSpan.Zero, "/data", null), _ => (75 * gib, 3 * gib));
        store = new MirroredFileStore(local, bucket, state, guard);

        var (sha, content) = blob();
        bucket.Objects[StoreKeys.Blob(sha)] = content;

        Assert.That(await readAsync(sha), Is.EqualTo(content));
        Assert.That(path(sha), Does.Not.Exist);
    }

    /// <summary>Eviction taking a file between its arrival and its opening costs nothing: the fetched copy is still in hand.</summary>
    [Test]
    public async Task AFileEvictedTheMomentItArrives_IsStillServed()
    {
        var fill = new LocalCacheFill(new ForgetfulFileStore(local));

        await using var opened = await fill.OpenAsync("files/gone", async (output, ct) => await output.WriteAsync(new byte[] { 1, 2, 3 }, ct));

        using var read = new MemoryStream();
        await opened.CopyToAsync(read);
        Assert.That(read.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    /// <summary>A package whose files cannot be reached right now is not a package that does not exist.</summary>
    [Test]
    public async Task APackageIsNotAbsent_BecauseTheBucketIsDown()
    {
        var (sha, content) = blob();
        bucket.Objects[StoreKeys.Blob(sha)] = content;
        var (versionId, key) = await versionAsync(("audio.mp3", sha, content.Length));
        var packages = new PackageCache(db, store);

        bucket.Down = true;
        Assert.ThrowsAsync<BlobUnavailableException>(() => packages.OpenAsync(versionId, key));

        bucket.Down = false;
        await using var package = await packages.OpenAsync(versionId, key);
        Assert.That(package, Is.Not.Null);
    }

    // ---------------------------------------------------------------------------------------------
    // Eviction.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task Eviction_TakesTheLeastRecentlyUsedFirst_UntilUnderTheCap()
    {
        var blobs = new List<byte[]>();

        for (int daysAgo = 1; daysAgo <= 4; daysAgo++)
            blobs.Add(await evictableAsync(usedAgo: TimeSpan.FromDays(daysAgo)));

        var result = await evictAsync(capBytes: 2 * mib);

        Assert.Multiple(() =>
        {
            Assert.That(result.Deleted, Is.EqualTo(2));
            Assert.That(blobs.Select(b => File.Exists(path(b))), Is.EqualTo(new[] { true, true, false, false }));
        });

        // And it comes back when it is asked for.
        Assert.That(await readAsync(blobs[3]), Has.Length.EqualTo(mib));
        Assert.That(path(blobs[3]), Does.Exist);
    }

    [Test]
    public async Task Eviction_TakesOnlyWhatTheBucketHolds_AtTheSameSize()
    {
        byte[] absent = await evictableAsync();
        byte[] different = await evictableAsync();
        byte[] mirrored = await evictableAsync();

        bucket.Objects.TryRemove(StoreKeys.Blob(absent), out _);
        bucket.Objects[StoreKeys.Blob(different)] = new byte[mib - 1];

        var result = await evictAsync(capBytes: 1);

        Assert.Multiple(() =>
        {
            Assert.That(path(absent), Does.Exist);
            Assert.That(path(different), Does.Exist);
            Assert.That(path(mirrored), Does.Not.Exist);
            Assert.That(result.Deleted, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Eviction_LeavesSmallNewAndDifficultyFiles()
    {
        byte[] small = await evictableAsync(size: mib - 1);
        byte[] uploadedToday = await evictableAsync(uploadedAgo: TimeSpan.FromHours(23));
        byte[] usedToday = await evictableAsync(usedAgo: TimeSpan.Zero);
        byte[] inProgress = await evictableAsync(usedAgo: TimeSpan.Zero, inDatabase: false);
        byte[] stray = await evictableAsync(inDatabase: false);
        byte[] difficulty = await evictableAsync();
        await versionAsync(("map.osu", difficulty, mib));

        await evictAsync(capBytes: 1);

        Assert.Multiple(() =>
        {
            Assert.That(path(small), Does.Exist, "under 1 MiB");
            Assert.That(path(uploadedToday), Does.Exist, "uploaded within the day");
            Assert.That(path(inProgress), Does.Exist, "written within the day, its upload not committed");
            Assert.That(path(difficulty), Does.Exist, "a .osu");
            Assert.That(path(usedToday), Does.Not.Exist, "used within the day, but no newer than its upload");
            Assert.That(path(stray), Does.Not.Exist);
        });
    }

    [Test]
    public async Task Eviction_StopsWhenTheBucketCannotAnswer()
    {
        byte[] sha = await evictableAsync();
        bucket.Down = true;

        Assert.ThrowsAsync<HttpRequestException>(() => evictAsync(capBytes: 1));
        Assert.That(path(sha), Does.Exist);
    }

    // ---------------------------------------------------------------------------------------------
    // The readout.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task TheReadout_CountsWithoutNamingAnything()
    {
        var mirrorOnly = configWith([]);
        var evicting = configWith(new() { [BlobCacheSweep.CapKey] = "4" });

        var off = JObject.FromObject(FileStores.Readout(new DisabledBlobBucket("not configured"), mirrorOnly, state, 7));
        var before = JObject.FromObject(FileStores.Readout(bucket, mirrorOnly, state, 7));

        var (sha, _) = await writtenAsync();
        await File.WriteAllBytesAsync(path(sha), [9]);
        await writtenAsync();
        await mirror.CheckAsync();
        await mirror.UploadPendingAsync();

        var after = JObject.FromObject(FileStores.Readout(bucket, evicting, state, 2));

        Assert.Multiple(() =>
        {
            Assert.That((string?)off["mode"], Is.EqualTo("off"));
            Assert.That((int)off["local"]!, Is.EqualTo(7));
            Assert.That(off["pending"]!.Type, Is.EqualTo(JTokenType.Null));

            Assert.That((string?)before["mode"], Is.EqualTo("mirror"));
            Assert.That(before["pending"]!.Type, Is.EqualTo(JTokenType.Null), "not zero: nobody has looked");
            Assert.That(before["lastFullCheckAt"]!.Type, Is.EqualTo(JTokenType.Null));

            Assert.That((string?)after["mode"], Is.EqualTo("evict"));
            Assert.That((int)after["pending"]!, Is.EqualTo(1));
            Assert.That((int)after["mirrored"]!, Is.EqualTo(1));
            Assert.That(after["lastFullCheckAt"]!.Type, Is.Not.EqualTo(JTokenType.Null));
            Assert.That((string?)after["lastError"], Is.Not.Null.And.Not.Contains(Convert.ToHexStringLower(sha)));
        });
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers.
    // ---------------------------------------------------------------------------------------------

    private static IConfiguration configWith(Dictionary<string, string?> values)
        => new ConfigurationBuilder()
           .AddInMemoryCollection(new Dictionary<string, string?>(values) { [LocalFileStore.RootConfigKey] = Path.Combine(Path.GetTempPath(), "typebeat-blobs-config") })
           .Build();

    private static (byte[] Sha, byte[] Content) blob()
    {
        byte[] content = Encoding.UTF8.GetBytes("blob " + Guid.NewGuid().ToString("N"));
        return (SHA256.HashData(content), content);
    }

    /// <summary>A blob on the disk that the store never saw arrive.</summary>
    private async Task<(byte[] Sha, byte[] Content)> storedAsync()
    {
        var (sha, content) = blob();
        await local.WriteBlobIfAbsentAsync(sha, new MemoryStream(content));
        return (sha, content);
    }

    /// <summary>A blob written through the store, so in line for the mirror.</summary>
    private async Task<(byte[] Sha, byte[] Content)> writtenAsync()
    {
        var (sha, content) = blob();
        await store.WriteBlobIfAbsentAsync(sha, new MemoryStream(content));
        return (sha, content);
    }

    /// <summary>A blob that may be evicted: 1 MiB, uploaded and last used a month ago, and in the bucket.</summary>
    private async Task<byte[]> evictableAsync(int size = mib, TimeSpan? usedAgo = null, TimeSpan? uploadedAgo = null, bool inDatabase = true)
    {
        byte[] content = RandomNumberGenerator.GetBytes(size);
        byte[] sha = SHA256.HashData(content);
        var monthAgo = TimeSpan.FromDays(30);

        await local.WriteBlobIfAbsentAsync(sha, new MemoryStream(content));
        File.SetLastWriteTimeUtc(path(sha), DateTime.UtcNow - (usedAgo ?? monthAgo));
        bucket.Objects[StoreKeys.Blob(sha)] = content;

        if (inDatabase)
        {
            await using var conn = await db.OpenAsync();
            await conn.ExecuteAsync("INSERT INTO files (sha256, size, first_seen_at) VALUES (@sha, @size, @at)",
                new { sha, size = (long)size, at = DateTime.UtcNow - (uploadedAgo ?? monthAgo) });
        }

        return sha;
    }

    /// <summary>A set version made of these files, whose blobs the caller has placed.</summary>
    private async Task<(long Id, string Key)> versionAsync(params (string Filename, byte[] Sha, int Size)[] files)
    {
        await using var conn = await db.OpenAsync();

        long setId = await conn.ExecuteScalarAsync<long>("INSERT INTO beatmapsets (owner_id) VALUES (@ownerId) RETURNING id", new { ownerId });
        string key = StoreKeys.Package(setId, 1);
        long versionId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO set_versions (set_id, version_no, package_key) VALUES (@setId, 1, @key) RETURNING id", new { setId, key });

        foreach (var (filename, sha, size) in files)
        {
            await conn.ExecuteAsync("INSERT INTO files (sha256, size) VALUES (@sha, @size) ON CONFLICT DO NOTHING", new { sha, size = (long)size });
            await conn.ExecuteAsync("INSERT INTO version_files (version_id, sha256, filename) VALUES (@versionId, @sha, @filename)", new { versionId, sha, filename });
        }

        return (versionId, key);
    }

    private Task<LruSweep.Result> evictAsync(long capBytes)
        => BlobCacheSweep.RunOnceAsync(db, local, bucket, capBytes, DateTimeOffset.UtcNow, NullLogger.Instance);

    private string path(byte[] sha) => Path.Combine(fileRoot, "files", Convert.ToHexStringLower(sha));

    private async Task<byte[]> readAsync(byte[] sha)
    {
        await using var stream = await store.OpenBlobReadAsync(sha);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    /// <summary>A store that has lost every object by the time it is opened.</summary>
    private sealed class ForgetfulFileStore(IFileStore inner) : IFileStore
    {
        public Task<Stream?> OpenObjectReadAsync(string key, CancellationToken ct = default) => Task.FromResult<Stream?>(null);

        public Task<bool> WriteBlobIfAbsentAsync(byte[] sha256, Stream content, CancellationToken ct = default) => inner.WriteBlobIfAbsentAsync(sha256, content, ct);
        public Task<bool> BlobExistsAsync(byte[] sha256, CancellationToken ct = default) => inner.BlobExistsAsync(sha256, ct);
        public Task<Stream> OpenBlobReadAsync(byte[] sha256, CancellationToken ct = default) => inner.OpenBlobReadAsync(sha256, ct);
        public Task WriteObjectAsync(string key, Stream content, CancellationToken ct = default) => inner.WriteObjectAsync(key, content, ct);
        public Task<bool> ObjectExistsAsync(string key, CancellationToken ct = default) => inner.ObjectExistsAsync(key, ct);
        public Task DeleteObjectAsync(string key, CancellationToken ct = default) => inner.DeleteObjectAsync(key, ct);
    }
}
