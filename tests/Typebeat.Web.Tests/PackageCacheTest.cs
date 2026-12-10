using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests;

/// <summary>
/// The assembled packages as a cache (backlog 530): what a rebuild produces, that it happens once,
/// what happens when it cannot, and what the cache sweep may and may not delete. No host: the
/// download route's half is in Bss/PublicObjectStoreTest and Bss/BssSubmissionFlowTest.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PackageCacheTest
{
    private const long gib = 1024L * 1024 * 1024;

    private static readonly string database_name = TestDatabase.NameFor("typebeat_pkgcachetests");

    private static readonly string connection_string = TestDatabase.ConnectionStringFor(database_name);

    private NpgsqlDataSource dataSource = null!;
    private Db db = null!;
    private long ownerId;

    private string fileRoot = null!;
    private LocalFileStore local = null!;
    private CountingFileStore counting = null!;
    private PackageCache cache = null!;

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
            "INSERT INTO users (username, email, password_hash, country_code) VALUES ('cache owner', 'cache.owner@example.com', 'x', 'US') RETURNING id");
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
        fileRoot = Path.Combine(Path.GetTempPath(), "typebeat-pkgcache-" + Guid.NewGuid().ToString("N"));
        local = new LocalFileStore(fileRoot);
        counting = new CountingFileStore(local);
        cache = new PackageCache(db, counting);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(fileRoot, recursive: true);

    // ---------------------------------------------------------------------------------------------
    // The assembler.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task ARebuiltPackage_IsTheOneThatWasDeleted()
    {
        var version = await createVersionAsync();

        // As a version cut assembles it, from a manifest in another order than the stored one.
        var files = version.Files.Reverse().ToList();
        await PackageAssembler.StoreAsync(local, version.Key, files);
        byte[] original = await File.ReadAllBytesAsync(path(version.Key));

        File.Delete(path(version.Key));

        byte[] rebuilt = await readAsync(await cache.OpenAsync(version.Id, version.Key));

        Assert.Multiple(() =>
        {
            Assert.That(rebuilt, Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(path(version.Key)), Is.EqualTo(original), "and it is stored again");
        });

        using var zip = new ZipArchive(new MemoryStream(rebuilt));

        Assert.Multiple(() =>
        {
            // Two builds in the same test land in the same second, so the bytes alone would not
            // notice a clock being read.
            Assert.That(zip.Entries.Select(e => e.LastWriteTime.Year), Is.All.EqualTo(1980));
            Assert.That(zip.Entries.Select(e => e.FullName), Is.EqualTo(version.Files.Select(f => f.Filename).Order(StringComparer.Ordinal)));
        });

        foreach (var file in version.Files)
        {
            using var entry = zip.GetEntry(file.Filename)!.Open();
            Assert.That(SHA256.HashData(entry), Is.EqualTo(file.Sha256), file.Filename);
        }
    }

    [Test]
    public async Task CompressedFilesAreStoredAsTheyAre_AndTextIsDeflated()
    {
        byte[] content = Encoding.UTF8.GetBytes(new string('a', 4096));
        var version = await createVersionAsync(
            ("map.osu", content), ("notes.txt", content), ("audio.MP3", content), ("sb/clip.mp4", content), ("bg.jpg", content), ("font.woff2", content));

        using var zip = new ZipArchive((await cache.OpenAsync(version.Id, version.Key))!);

        Assert.Multiple(() =>
        {
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName is "map.osu" or "notes.txt")
                    Assert.That(entry.CompressedLength, Is.LessThan(entry.Length), entry.FullName);
                else
                    Assert.That(entry.CompressedLength, Is.EqualTo(entry.Length), entry.FullName);
            }
        });
    }

    // ---------------------------------------------------------------------------------------------
    // The opener.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task AStoredPackage_IsServedAsItIs()
    {
        var version = await createVersionAsync();
        await local.WriteObjectAsync(version.Key, new MemoryStream([1, 2, 3]));

        byte[] served = await readAsync(await cache.OpenAsync(version.Id, version.Key));

        Assert.Multiple(() =>
        {
            Assert.That(served, Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(counting.BlobReads, Is.Zero);
        });
    }

    [Test]
    public async Task ConcurrentRequests_BuildItOnce()
    {
        var version = await createVersionAsync();
        counting.BlobReadDelay = TimeSpan.FromMilliseconds(50);

        byte[][] served = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await Task.Yield();
            return await readAsync(await cache.OpenAsync(version.Id, version.Key));
        }));

        Assert.Multiple(() =>
        {
            Assert.That(served, Is.All.EqualTo(served[0]));
            Assert.That(counting.BlobReads, Is.EqualTo(version.Files.Count), "one read of each file, so one build");
            Assert.That(counting.ObjectWrites, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ARequestThatGivesUp_DoesNotStopTheBuild()
    {
        var version = await createVersionAsync();
        counting.BlobReadDelay = TimeSpan.FromMilliseconds(100);

        using var gaveUp = new CancellationTokenSource();
        var first = cache.OpenAsync(version.Id, version.Key, gaveUp.Token);
        await gaveUp.CancelAsync();

        try
        {
            await using var _ = await first;
        }
        catch (OperationCanceledException)
        {
            // How the request itself ends is its own affair.
        }

        Assert.That(path(version.Key), Does.Exist);
    }

    [Test]
    public async Task AVersionThatCannotBeRebuilt_IsAbsent_AndLeavesNothingBehind()
    {
        var missingBlob = await createVersionAsync();
        File.Delete(path(StoreKeys.Blob(missingBlob.Files[^1].Sha256)));

        var noManifest = await createVersionAsync(files: []);

        var first = await cache.OpenAsync(missingBlob.Id, missingBlob.Key);
        var second = await cache.OpenAsync(noManifest.Id, noManifest.Key);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Null);
            Assert.That(second, Is.Null);
            Assert.That(local.List("packages/"), Is.Empty);
            Assert.That(Directory.Exists(path("packages")) ? Directory.GetFiles(path("packages"), "*", SearchOption.AllDirectories) : [], Is.Empty);
        });
    }

    [Test]
    public async Task BelowTheDiskFloor_ThePackageIsServedFromATempFile_AndNotStored()
    {
        var version = await createVersionAsync();
        cache = new PackageCache(db, counting, guardWithFree(3 * gib));

        var first = (FileStream)(await cache.OpenAsync(version.Id, version.Key))!;
        var overlapping = (FileStream)(await cache.OpenAsync(version.Id, version.Key))!;
        string scratch = first.Name;

        Assert.Multiple(() =>
        {
            Assert.That(first.CanSeek, Is.True);
            Assert.That(path(version.Key), Does.Not.Exist);
            Assert.That(overlapping.Name, Is.EqualTo(scratch), "two requests at once share the one file");
            Assert.That(counting.BlobReads, Is.EqualTo(version.Files.Count));
        });

        byte[] a = await readAsync(first);
        byte[] b = await readAsync(overlapping);

        Assert.Multiple(() =>
        {
            Assert.That(a, Is.EqualTo(b));
            Assert.That(scratch, Does.Not.Exist, "gone once both are closed");
        });

        // And the next request starts over rather than finding a file that is not there.
        Assert.That(await readAsync(await cache.OpenAsync(version.Id, version.Key)), Is.EqualTo(a));

        await PackageAssembler.StoreAsync(local, version.Key, version.Files);
        Assert.That(a, Is.EqualTo(await File.ReadAllBytesAsync(path(version.Key))), "the same bytes the store would hold");
    }

    // ---------------------------------------------------------------------------------------------
    // Last use.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task OpeningAFile_RecordsTheUse_AtMostHourly_AndOnlyForCachedPrefixes()
    {
        byte[] content = [1, 2, 3];
        byte[] sha = SHA256.HashData(content);

        string[] keys = ["packages/1/1.typb", "packages/1/2.typb", "packages/1/3.typb", "covers/1/1/card.jpg"];

        foreach (string key in keys)
            await local.WriteObjectAsync(key, new MemoryStream(content));

        await local.WriteBlobIfAbsentAsync(sha, new MemoryStream(content));

        var old = DateTime.UtcNow.AddHours(-3);
        var recent = DateTime.UtcNow.AddMinutes(-30);

        setUsed(keys[0], old);
        setUsed(keys[1], recent);
        setUsed(keys[2], old);
        setUsed(keys[3], old);
        setUsed(StoreKeys.Blob(sha), old);

        foreach (string key in new[] { keys[0], keys[1], keys[3] })
            (await local.OpenObjectReadAsync(key))!.Dispose();

        local.OpenUnrecorded(keys[2])!.Dispose();
        (await local.OpenBlobReadAsync(sha)).Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(used(keys[0]), Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
            Assert.That(used(keys[1]), Is.EqualTo(recent).Within(TimeSpan.FromSeconds(2)));
            Assert.That(used(keys[2]), Is.EqualTo(old).Within(TimeSpan.FromSeconds(2)));
            Assert.That(used(keys[3]), Is.EqualTo(old).Within(TimeSpan.FromSeconds(2)));
            Assert.That(used(StoreKeys.Blob(sha)), Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
        });
    }

    // ---------------------------------------------------------------------------------------------
    // The sweep.
    // ---------------------------------------------------------------------------------------------

    [Test]
    public async Task Sweep_DeletesTheLeastRecentlyUsedFirst_UntilUnderTheCap()
    {
        var versions = new List<Version>();

        for (int hoursAgo = 1; hoursAgo <= 4; hoursAgo++)
        {
            var version = await createVersionAsync();
            await storePackageAsync(version.Key, bytes: 1000);
            setUsed(version.Key, DateTime.UtcNow.AddHours(-hoursAgo));
            versions.Add(version);
        }

        var result = await sweepAsync(capBytes: 2000);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new LruSweep.Result(4000, 2000, 2, 0)));
            Assert.That(versions.Select(v => File.Exists(path(v.Key))), Is.EqualTo(new[] { true, true, false, false }));
        });

        // Under the cap now: nothing more goes.
        Assert.That((await sweepAsync(capBytes: 2000)).Deleted, Is.Zero);

        // The one that went is rebuilt when next asked for.
        Assert.That(await readAsync(await cache.OpenAsync(versions[3].Id, versions[3].Key)), Is.Not.Empty);
    }

    [Test]
    public async Task Sweep_KeepsWhatCouldNotBeRebuilt()
    {
        var missingBlob = await createVersionAsync();
        var noManifest = await createVersionAsync(files: []);
        var rebuildable = await createVersionAsync();

        File.Delete(path(StoreKeys.Blob(missingBlob.Files[0].Sha256)));

        string unnamed = StoreKeys.Package(987654321, 1);

        foreach (string key in new[] { missingBlob.Key, noManifest.Key, unnamed, rebuildable.Key })
            await storePackageAsync(key, bytes: 1000);

        var result = await sweepAsync(capBytes: 1);

        Assert.Multiple(() =>
        {
            Assert.That(path(missingBlob.Key), Does.Exist, "a file it is made of is gone");
            Assert.That(path(noManifest.Key), Does.Exist, "its version lists no files");
            Assert.That(path(unnamed), Does.Exist, "no version names it");
            Assert.That(path(rebuildable.Key), Does.Not.Exist);
            Assert.That(result, Is.EqualTo(new LruSweep.Result(4000, 3000, 1, 3)));
        });
    }

    [Test]
    public async Task Sweep_KeepsEverything_WhenTheBlobsCannotBeChecked()
    {
        var version = await createVersionAsync();
        await storePackageAsync(version.Key, bytes: 1000);
        counting.FailExists = true;

        Assert.ThrowsAsync<IOException>(() => sweepAsync(capBytes: 1));
        Assert.That(path(version.Key), Does.Exist);
    }

    [Test]
    [Platform("Win", Reason = "an open file can always be deleted elsewhere")]
    public async Task Sweep_CarriesOnPastAFileItCannotDelete()
    {
        var held = await createVersionAsync();
        var free = await createVersionAsync();

        foreach (string key in new[] { held.Key, free.Key })
            await storePackageAsync(key, bytes: 1000);

        setUsed(held.Key, DateTime.UtcNow.AddHours(-9));

        LruSweep.Result result;

        using (new FileStream(path(held.Key), FileMode.Open, FileAccess.Read, FileShare.None))
            result = await sweepAsync(capBytes: 1);

        Assert.Multiple(() =>
        {
            Assert.That(result.Deleted, Is.EqualTo(1));
            Assert.That(path(held.Key), Does.Exist);
            Assert.That(path(free.Key), Does.Not.Exist);
        });
    }

    [TestCase(null, 2 * gib)]
    [TestCase("", 2 * gib)]
    [TestCase("not a number", 2 * gib)]
    [TestCase("0.5", gib / 2)]
    [TestCase("20", 20 * gib)]
    [TestCase("0", null)]
    [TestCase("-1", null)]
    public void TheCap_ComesFromTheEnvironment(string? configured, long? expected)
        => Assert.That(LruSweep.CapBytes(configured, PackageCacheSweep.DefaultCapGb), Is.EqualTo(expected));

    // ---------------------------------------------------------------------------------------------
    // Helpers.
    // ---------------------------------------------------------------------------------------------

    private sealed record Version(long Id, string Key, IReadOnlyList<PackageFileEntry> Files);

    /// <summary>A set with one version, its files stored. The content is this version's alone.</summary>
    private async Task<Version> createVersionAsync(params (string Filename, byte[] Content)[] files)
    {
        await using var conn = await db.OpenAsync();

        long setId = await conn.ExecuteScalarAsync<long>("INSERT INTO beatmapsets (owner_id) VALUES (@ownerId) RETURNING id", new { ownerId });
        string key = StoreKeys.Package(setId, 1);

        long versionId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO set_versions (set_id, version_no, package_key) VALUES (@setId, 1, @key) RETURNING id", new { setId, key });

        var entries = new List<PackageFileEntry>();

        foreach (var (filename, content) in files)
        {
            byte[] sha = SHA256.HashData(content);

            await conn.ExecuteAsync("INSERT INTO files (sha256, size) VALUES (@sha, @size) ON CONFLICT DO NOTHING", new { sha, size = content.LongLength });
            await conn.ExecuteAsync("INSERT INTO version_files (version_id, sha256, filename) VALUES (@versionId, @sha, @filename)", new { versionId, sha, filename });
            await local.WriteBlobIfAbsentAsync(sha, new MemoryStream(content));

            entries.Add(new PackageFileEntry(sha, content.LongLength, filename));
        }

        return new Version(versionId, key, entries);
    }

    private Task<Version> createVersionAsync()
    {
        string unique = Guid.NewGuid().ToString("N");

        return createVersionAsync(
            ("map.osu", Encoding.UTF8.GetBytes("osu file " + unique)),
            ("audio.mp3", Encoding.UTF8.GetBytes("audio " + unique)),
            ("Zebra.png", Encoding.UTF8.GetBytes("picture " + unique)));
    }

    private Task storePackageAsync(string key, int bytes) => local.WriteObjectAsync(key, new MemoryStream(new byte[bytes]));

    private Task<LruSweep.Result> sweepAsync(long capBytes)
        => PackageCacheSweep.RunOnceAsync(db, local, counting, capBytes, NullLogger.Instance);

    private string path(string key) => Path.Combine(fileRoot, key.Replace('/', Path.DirectorySeparatorChar));

    private void setUsed(string key, DateTime utc) => File.SetLastWriteTimeUtc(path(key), utc);

    private DateTime used(string key) => File.GetLastWriteTimeUtc(path(key));

    private static async Task<byte[]> readAsync(Stream? stream)
    {
        Assert.That(stream, Is.Not.Null);

        await using (stream)
        {
            using var buffer = new MemoryStream();
            await stream!.CopyToAsync(buffer);
            return buffer.ToArray();
        }
    }

    private static DiskGuard guardWithFree(long freeBytes)
        => new(new DiskGuardOptions(10 * gib, 5 * gib, 2 * gib, TimeSpan.Zero, "/data", null), _ => (75 * gib, freeBytes));

    /// <summary>A file store that counts what the cache asks of it.</summary>
    private sealed class CountingFileStore(IFileStore inner) : IFileStore
    {
        private int blobReads;
        private int objectWrites;

        public int BlobReads => blobReads;
        public int ObjectWrites => objectWrites;
        public TimeSpan BlobReadDelay { get; set; }
        public bool FailExists { get; set; }

        public Task<bool> WriteBlobIfAbsentAsync(byte[] sha256, Stream content, CancellationToken ct = default) => inner.WriteBlobIfAbsentAsync(sha256, content, ct);

        public Task<bool> BlobExistsAsync(byte[] sha256, CancellationToken ct = default)
            => FailExists ? throw new IOException("cannot tell") : inner.BlobExistsAsync(sha256, ct);

        public async Task<Stream> OpenBlobReadAsync(byte[] sha256, CancellationToken ct = default)
        {
            Interlocked.Increment(ref blobReads);
            await Task.Delay(BlobReadDelay, ct);
            return await inner.OpenBlobReadAsync(sha256, ct);
        }

        public Task WriteObjectAsync(string key, Stream content, CancellationToken ct = default)
        {
            Interlocked.Increment(ref objectWrites);
            return inner.WriteObjectAsync(key, content, ct);
        }

        public Task<bool> ObjectExistsAsync(string key, CancellationToken ct = default) => inner.ObjectExistsAsync(key, ct);
        public Task<Stream?> OpenObjectReadAsync(string key, CancellationToken ct = default) => inner.OpenObjectReadAsync(key, ct);
        public Task DeleteObjectAsync(string key, CancellationToken ct = default) => inner.DeleteObjectAsync(key, ct);
    }
}
