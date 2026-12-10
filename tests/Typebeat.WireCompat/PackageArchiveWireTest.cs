using System.Security.Cryptography;
using System.Text;
using typebeat.Game.IO.Archives;
using Typebeat.Web.Packages;

namespace Typebeat.WireCompat;

/// <summary>
/// The packages the server assembles, read by the game's own archive reader: the deflated and the
/// stored entries, both in a package file and in the audio-only download, which is zipped straight
/// into the response and so carries its sizes only after each entry.
/// </summary>
public class PackageArchiveWireTest
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task TheGameReadsEveryEntry(bool seekable)
    {
        var contents = new Dictionary<string, byte[]>
        {
            ["map.osu"] = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("osu file format v128\n", 200))),
            ["audio.mp3"] = RandomNumberGenerator.GetBytes(200_000),
            ["bg.jpg"] = RandomNumberGenerator.GetBytes(50_000),
            ["sb/empty.png"] = [],
        };

        var files = contents.Select(c => new PackageFileEntry(SHA256.HashData(c.Value), c.Value.Length, c.Key)).ToArray();

        using var package = new MemoryStream();

        await PackageAssembler.WriteAsync(
            seekable ? package : new ForwardOnly(package),
            files, (file, _) => Task.FromResult<Stream>(new MemoryStream(contents[file.Filename])));

        using var reader = new ZipArchiveReader(new MemoryStream(package.ToArray()), "package");

        Assert.That(reader.Filenames, Is.EquivalentTo(contents.Keys));

        foreach (var (name, expected) in contents)
        {
            using var stream = reader.GetStream(name);
            using var read = new MemoryStream();
            stream.CopyTo(read);

            Assert.That(read.ToArray(), Is.EqualTo(expected), name);
        }
    }

    /// <summary>A response body: written once, start to end.</summary>
    private sealed class ForwardOnly(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
