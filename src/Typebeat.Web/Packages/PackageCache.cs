using Typebeat.Web.Data;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// The assembled packages in the local store, which are a cache: everything in one can be put
/// together again from the version's manifest and blobs, so <see cref="PackageCacheSweep"/> deletes
/// the least recently used and <see cref="OpenAsync"/> rebuilds one when it is next asked for.
/// </summary>
public sealed class PackageCache(Db db, IFileStore fileStore, DiskGuard? disk = null, ILogger<PackageCache>? logger = null)
{
    private readonly LocalCacheFill fill = new(fileStore, disk);
    private readonly SemaphoreSlim sweepRequested = new(0, 1);

    /// <summary>
    /// Opens a version's package, seekable and at its start, rebuilding it first when it is not
    /// stored. Null when the version has no files on record or one of them is not stored any more:
    /// there is no package to be had.
    /// </summary>
    public async Task<Stream?> OpenAsync(long versionId, string packageKey, CancellationToken ct = default)
    {
        bool built = false;

        try
        {
            var package = await fill.OpenAsync(packageKey, async (output, token) =>
            {
                IReadOnlyList<PackageFileEntry> files;

                await using (var conn = await db.OpenAsync(token))
                    files = await PackageAssembler.ReadManifestAsync(conn, versionId);

                if (files.Count == 0)
                    throw new FileNotFoundException("The version has no files on record.");

                await PackageAssembler.WriteAsync(output, fileStore, files, token);
                built = true;
            }, ct);

            if (built)
                RequestSweep();

            return package;
        }
        catch (FileNotFoundException e)
        {
            logger?.LogWarning(e, "Package {Key} is not stored and cannot be rebuilt.", packageKey);
            return null;
        }
    }

    /// <summary>Asks for a cache sweep soon: a package has just been added.</summary>
    public void RequestSweep()
    {
        try
        {
            sweepRequested.Release();
        }
        catch (SemaphoreFullException)
        {
            // One is already asked for.
        }
    }

    /// <summary>Waits until a sweep is asked for, or for <paramref name="longest"/>.</summary>
    public Task WaitForSweepRequestAsync(TimeSpan longest, CancellationToken ct) => sweepRequested.WaitAsync(longest, ct);
}
