using System.Collections.Concurrent;

namespace Typebeat.Web.Storage;

/// <summary>
/// Opens an object the local store holds only as a cache: the stored copy when there is one, and
/// otherwise the object is made again (a package rebuilt, a blob fetched), stored and opened.
///
/// <list type="bullet">
/// <item>Callers asking for the same key at the same time share one making of it.</item>
/// <item>It is made in a temp file and only stored once it is whole, so a failure part way through
/// never leaves a partial object behind.</item>
/// <item>The making is not tied to the request that started it: a client that gives up and asks
/// again finds the object stored. <see cref="make_timeout"/> bounds it instead, so nothing can hold
/// a key for ever.</item>
/// <item>While the disk guard refuses uploads nothing is written to the store: the caller gets the
/// temp file itself, which deletes itself when closed.</item>
/// </list>
/// </summary>
public sealed class LocalCacheFill(IFileStore local, DiskGuard? disk = null)
{
    private static readonly TimeSpan make_timeout = TimeSpan.FromMinutes(10);

    private readonly KeyedLock locks = new();

    /// <summary>The temp file last served for a key while the disk was low, so requests that overlap share it.</summary>
    private readonly ConcurrentDictionary<string, string> lowDiskFiles = new(StringComparer.Ordinal);

    /// <summary>
    /// Opens <paramref name="key"/>, seekable and at its start. <paramref name="make"/> writes the
    /// object's bytes to the (seekable) stream it is given; whatever it throws reaches the caller.
    /// </summary>
    public async Task<Stream> OpenAsync(string key, Func<Stream, CancellationToken, Task> make, CancellationToken ct = default)
    {
        if (await local.OpenObjectReadAsync(key, ct) is { } cached)
            return cached;

        using (await locks.AcquireAsync(key, ct))
        {
            if (await local.OpenObjectReadAsync(key, ct) is { } justStored)
                return justStored;

            if (openLowDiskFile(key) is { } shared)
                return shared;

            using var timeout = new CancellationTokenSource(make_timeout);
            var scratch = CreateScratch();

            try
            {
                await make(scratch, timeout.Token);
                await scratch.FlushAsync(timeout.Token);
                scratch.Position = 0;

                if (disk is { Current.UploadsRefused: true })
                {
                    lowDiskFiles[key] = scratch.Name;
                    return scratch;
                }

                await local.WriteObjectAsync(key, scratch, timeout.Token);

                if (await local.OpenObjectReadAsync(key, ct) is { } stored)
                {
                    await scratch.DisposeAsync();
                    return stored;
                }

                // A cache sweep took it again already: the temp file holds the same bytes.
                scratch.Position = 0;
                return scratch;
            }
            catch
            {
                await scratch.DisposeAsync();
                throw;
            }
        }
    }

    /// <summary>A temp file that deletes itself when closed.</summary>
    public static FileStream CreateScratch()
        => new FileStream(
            Path.Combine(Path.GetTempPath(), "typebeat-cache-" + Guid.NewGuid().ToString("N") + ".tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

    /// <summary>A second handle on a temp file another request is still being served from, or null once that one is closed.</summary>
    private FileStream? openLowDiskFile(string key)
    {
        if (!lowDiskFiles.TryGetValue(key, out string? path))
            return null;

        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lowDiskFiles.TryRemove(key, out _);
            return null;
        }
    }
}
