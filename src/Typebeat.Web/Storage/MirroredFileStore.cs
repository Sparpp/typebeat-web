using System.Security.Cryptography;

namespace Typebeat.Web.Storage;

/// <summary>
/// <see cref="IFileStore"/> whose content-addressed blobs are kept in a private bucket as well
/// (<see cref="IBlobBucket"/>), so the local ones can be a cache. Everything else (covers,
/// packages, replays, downloads) is the local store's alone.
///
/// <list type="bullet">
/// <item>WRITES are local, and finished when the local file is. <see cref="BlobMirror"/> uploads it
/// afterwards, so the bucket being down neither fails nor slows an upload to the site.</item>
/// <item>READS are local when the file is there; otherwise the file is fetched, checked against its
/// hash and kept (<see cref="LocalCacheFill"/>).</item>
/// </list>
/// </summary>
public sealed class MirroredFileStore(LocalFileStore local, IBlobBucket bucket, BlobMirrorState state, DiskGuard? disk = null) : IFileStore
{
    private readonly LocalCacheFill fill = new(local, disk);

    /// <summary>
    /// Asks only the LOCAL store whether the blob is there already: one whose local copy was evicted
    /// is simply written again, which keeps the bucket out of every upload.
    /// </summary>
    public async Task<bool> WriteBlobIfAbsentAsync(byte[] sha256, Stream content, CancellationToken ct = default)
    {
        bool written = await local.WriteBlobIfAbsentAsync(sha256, content, ct);

        if (written)
            state.Enqueue(StoreKeys.Blob(sha256));

        return written;
    }

    /// <exception cref="BlobUnavailableException">It is not stored locally and the bucket could not be asked: the answer is unknown.</exception>
    public async Task<bool> BlobExistsAsync(byte[] sha256, CancellationToken ct = default)
    {
        if (await local.BlobExistsAsync(sha256, ct))
            return true;

        try
        {
            return await bucket.StatAsync(StoreKeys.Blob(sha256), ct) != null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            state.Failed("lookup", e);
            throw new BlobUnavailableException($"The bucket could not be asked for blob {Convert.ToHexStringLower(sha256)}.", e);
        }
    }

    /// <exception cref="FileNotFoundException">Neither the disk nor the bucket holds it.</exception>
    /// <exception cref="BlobUnavailableException">It is not stored locally and the bucket could not hand it over.</exception>
    public Task<Stream> OpenBlobReadAsync(byte[] sha256, CancellationToken ct = default)
        => fill.OpenAsync(StoreKeys.Blob(sha256), (output, token) => fetchAsync(sha256, output, token), ct);

    private async Task fetchAsync(byte[] sha256, Stream output, CancellationToken ct)
    {
        string name = Convert.ToHexStringLower(sha256);
        bool found;

        try
        {
            found = await bucket.DownloadAsync(StoreKeys.Blob(sha256), output, ct);

            if (found)
            {
                output.Position = 0;

                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(output, ct)) != name)
                    throw new InvalidDataException($"The bucket's copy of blob {name} is not the file its name says.");
            }
        }
        catch (Exception e)
        {
            state.Failed("download", e);
            throw new BlobUnavailableException($"Blob {name} could not be fetched from the bucket.", e);
        }

        if (!found)
            throw new FileNotFoundException($"Blob {name} is not stored.");
    }

    public Task WriteObjectAsync(string key, Stream content, CancellationToken ct = default) => local.WriteObjectAsync(key, content, ct);

    public Task<bool> ObjectExistsAsync(string key, CancellationToken ct = default) => local.ObjectExistsAsync(key, ct);

    public Task<Stream?> OpenObjectReadAsync(string key, CancellationToken ct = default) => local.OpenObjectReadAsync(key, ct);

    public Task DeleteObjectAsync(string key, CancellationToken ct = default) => local.DeleteObjectAsync(key, ct);
}
