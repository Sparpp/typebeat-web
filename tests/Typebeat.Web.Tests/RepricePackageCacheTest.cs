using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Typebeat.Tools.RepriceReport;

namespace Typebeat.Web.Tests;

/// <summary>
/// The package cache of tools/reprice-report, which it shares with tools/score-recalc: a set that was
/// uploaded again since it was cached is fetched again, and the older package is kept for the other tool.
/// </summary>
[TestFixture]
public class RepricePackageCacheTest
{
    [Test]
    public async Task ASetUploadedAgainSinceItWasCachedIsFetchedAgain()
    {
        var (before, _) = Package("first upload");
        var (after, hash) = Package("second upload");

        string cache = Directory.CreateTempSubdirectory("typebeat-reprice-").FullName;

        try
        {
            using var site = new Site(after);
            using var packages = new PackageSource("http://site.test", cache, site);

            await File.WriteAllBytesAsync(Path.Combine(cache, "sets", "1.osz"), before);
            await File.WriteAllBytesAsync(Path.Combine(cache, "sets", "2.osz"), after);

            await packages.IndexSetAsync(2, [hash], CancellationToken.None);
            Assert.That(site.Requests, Is.Zero, "a package that is still right costs no request");

            using var other = new PackageSource("http://site.test", cache, site);
            await other.IndexSetAsync(1, [hash], CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(other.OsuForHash(hash), Is.Not.Null);
                Assert.That(File.ReadAllBytes(Path.Combine(cache, "sets", "1.osz")), Is.EqualTo(after));
                Assert.That(File.ReadAllBytes(Directory.GetFiles(Path.Combine(cache, "sets"), "1-*.osz").Single()), Is.EqualTo(before));
            });
        }
        finally
        {
            Directory.Delete(cache, true);
        }
    }

    private static (byte[] Package, string Hash) Package(string title)
    {
        byte[] osu = Encoding.UTF8.GetBytes($"osu file format v14\n\n[Metadata]\nTitle:{title}\n");

        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("map.osu").Open())
            entry.Write(osu);

        return (buffer.ToArray(), Convert.ToHexStringLower(MD5.HashData(osu)));
    }

    private sealed class Site(byte[] package) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) });
        }
    }
}
