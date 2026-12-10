using System.IO.Compression;
using Dapper;
using Npgsql;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// The one place a set version's package (.typb) is put together from the version's stored files.
///
/// <para>The same files always make the same bytes: entries go in ordinal filename order and all
/// carry one fixed time, so a package deleted from the cache and built again is the one a paused
/// download started on. Each file's own bytes are copied untouched, so every .osu keeps the MD5 its
/// leaderboards are keyed on.</para>
/// </summary>
public static class PackageAssembler
{
    private static readonly DateTimeOffset entry_time = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// File types that are compressed already, stored as they are: deflating them again is most of a
    /// package's build time and saves next to nothing. Only a speed choice, so this list has nothing
    /// to agree with: a type it does not know is deflated.
    /// </summary>
    private static readonly HashSet<string> compressed_extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".opus", ".flac", ".m4a", ".aac",
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".flv", ".wmv", ".mpg", ".mpeg", ".ogv", ".3gp",
        ".jpg", ".jpeg", ".png", ".webp", ".gif",
        ".woff", ".woff2",
    };

    /// <summary>
    /// Writes the package of <paramref name="files"/> to <paramref name="output"/>, which stays
    /// open. <paramref name="open"/> opens each file's content, and each is closed once copied.
    /// </summary>
    public static async Task WriteAsync(
        Stream output, IEnumerable<PackageFileEntry> files, Func<PackageFileEntry, CancellationToken, Task<Stream>> open, CancellationToken ct = default)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        foreach (var file in files.OrderBy(f => f.Filename, StringComparer.Ordinal))
        {
            var entry = zip.CreateEntry(file.Filename,
                compressed_extensions.Contains(Path.GetExtension(file.Filename)) ? CompressionLevel.NoCompression : CompressionLevel.Optimal);

            entry.LastWriteTime = entry_time;

            await using var target = entry.Open();
            await using var content = await open(file, ct);
            await content.CopyToAsync(target, ct);
        }
    }

    /// <summary>Writes the package of <paramref name="files"/> from the blobs of <paramref name="store"/>.</summary>
    /// <exception cref="FileNotFoundException">A file's blob is not stored.</exception>
    public static Task WriteAsync(Stream output, IFileStore store, IEnumerable<PackageFileEntry> files, CancellationToken ct = default)
        => WriteAsync(output, files, (file, token) => store.OpenBlobReadAsync(file.Sha256, token), ct);

    /// <summary>
    /// Assembles and stores the package of a version being cut. Reading it back out of the blobs,
    /// rather than out of the upload, also proves every one of them was stored.
    /// </summary>
    /// <exception cref="FileNotFoundException">A file's blob is not stored.</exception>
    public static async Task StoreAsync(IFileStore store, string packageKey, IEnumerable<PackageFileEntry> files, CancellationToken ct = default)
    {
        await using var scratch = LocalCacheFill.CreateScratch();

        await WriteAsync(scratch, store, files, ct);

        scratch.Position = 0;
        await store.WriteObjectAsync(packageKey, scratch, ct);
    }

    /// <summary>The files of one set version, in filename order.</summary>
    public static async Task<IReadOnlyList<PackageFileEntry>> ReadManifestAsync(NpgsqlConnection conn, long versionId, NpgsqlTransaction? tx = null)
    {
        var rows = await conn.QueryAsync<(byte[] Sha256, long Size, string Filename)>(
            """
            SELECT vf.sha256 AS Sha256, f.size AS Size, vf.filename AS Filename
            FROM version_files vf
            JOIN files f ON f.sha256 = vf.sha256
            WHERE vf.version_id = @versionId
            ORDER BY vf.filename
            """,
            new { versionId }, tx);

        return rows.Select(r => new PackageFileEntry(r.Sha256, r.Size, r.Filename)).ToList();
    }
}
