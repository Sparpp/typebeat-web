using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests;

/// <summary>
/// <see cref="R2BlobBucket"/>, the part of the private bucket that really speaks S3, against a
/// stand-in that answers as R2's API does: what counts as "not there" and what counts as a failure
/// (eviction deletes files on the strength of that), and that uploads go up in the shape R2 takes.
/// </summary>
[TestFixture]
public class R2BlobBucketTest
{
    private HttpListener listener = null!;
    private R2BlobBucket bucket = null!;
    private Func<HttpListenerRequest, (int Status, string Xml, byte[] Body)> answer = null!;
    private readonly List<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)> requests = [];

    [SetUp]
    public void SetUp()
    {
        int port;

        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        requests.Clear();
        _ = Task.Run(serveAsync);

        bucket = new R2BlobBucket(new BlobBucketOptions
        {
            Endpoint = $"http://localhost:{port}", Bucket = "stored-files", AccessKeyId = "id", SecretAccessKey = "secret",
        });
    }

    [TearDown]
    public void TearDown()
    {
        bucket.Dispose();
        listener.Close();
    }

    [Test]
    public async Task AnObjectThatIsThere()
    {
        byte[] content = RandomNumberGenerator.GetBytes(5000);
        answer = _ => (200, "", content);

        using var copy = new MemoryStream();
        bool found = await bucket.DownloadAsync("files/a", copy);
        long? size = await bucket.StatAsync("files/a");

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(copy.ToArray(), Is.EqualTo(content));
            Assert.That(size, Is.EqualTo(5000));
            Assert.That(requests.Select(r => (r.Method, r.Path)), Is.EqualTo(new[] { ("GET", "/stored-files/files/a"), ("HEAD", "/stored-files/files/a") }));
        });
    }

    [Test]
    public async Task AnObjectThatIsNotThere()
    {
        answer = _ => (404, error("NoSuchKey"), []);

        Assert.That(await bucket.DownloadAsync("files/a", new MemoryStream()), Is.False);
        Assert.That(await bucket.StatAsync("files/a"), Is.Null);
    }

    [TestCase(404, "NoSuchBucket")]
    [TestCase(403, "AccessDenied")]
    public void AFailureIsNotAnAbsence(int status, string code)
    {
        answer = _ => (status, error(code), []);

        Assert.That(() => bucket.DownloadAsync("files/a", new MemoryStream()), Throws.InstanceOf<AmazonS3Exception>());
        Assert.That(() => bucket.ListAsync("files/"), Throws.InstanceOf<AmazonS3Exception>());

        if (status == 403)
            Assert.That(() => bucket.StatAsync("files/a"), Throws.InstanceOf<AmazonS3Exception>());
    }

    [Test]
    public async Task AnUpload_IsSignedWhole_WithNoChecksumTrailer()
    {
        byte[] content = RandomNumberGenerator.GetBytes(300_000);
        answer = _ => (200, "", []);

        await bucket.PutAsync("files/a", new MemoryStream(content));

        var (method, path, headers, body) = requests.Single();

        Assert.Multiple(() =>
        {
            Assert.That((method, path), Is.EqualTo(("PUT", "/stored-files/files/a")));
            Assert.That(body, Is.EqualTo(content));
            Assert.That(headers["x-amz-content-sha256"], Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(content))));
            Assert.That(headers.Keys, Has.None.StartsWith("x-amz-checksum").And.None.EqualTo("x-amz-trailer"));
        });
    }

    [Test]
    public async Task AListing_IsReadToTheEnd()
    {
        answer = request => (200,
            request.QueryString["continuation-token"] == null
                ? "<ListBucketResult><IsTruncated>true</IsTruncated><NextContinuationToken>more</NextContinuationToken><Contents><Key>files/a</Key><Size>1</Size></Contents></ListBucketResult>"
                : "<ListBucketResult><IsTruncated>false</IsTruncated><Contents><Key>files/b</Key><Size>2</Size></Contents></ListBucketResult>",
            []);

        Assert.That(await bucket.ListAsync("files/"), Is.EquivalentTo(new Dictionary<string, long> { ["files/a"] = 1, ["files/b"] = 2 }));
    }

    private static string error(string code) => $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>{code}</Code><Message>no</Message></Error>";

    private async Task serveAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;

            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            using var sent = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(sent);

            requests.Add((context.Request.HttpMethod, context.Request.Url!.AbsolutePath,
                context.Request.Headers.AllKeys.OfType<string>().ToDictionary(k => k.ToLowerInvariant(), k => context.Request.Headers[k]!), sent.ToArray()));

            var (status, xml, body) = answer(context.Request);
            byte[] bytes = xml.Length > 0 ? Encoding.UTF8.GetBytes(xml) : body;

            context.Response.StatusCode = status;
            context.Response.ContentType = xml.Length > 0 ? "application/xml" : "application/octet-stream";
            context.Response.ContentLength64 = bytes.Length;

            if (context.Request.HttpMethod != "HEAD")
                await context.Response.OutputStream.WriteAsync(bytes);

            context.Response.Close();
        }
    }
}
