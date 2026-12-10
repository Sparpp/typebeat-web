using System.Globalization;

namespace Typebeat.Web.Storage;

/// <summary>
/// Brings a set of cached local files back under a size cap, deleting the least recently used first
/// (<see cref="LocalObject.LastUsedUtc"/>). What may be deleted is the caller's to say, file by file,
/// at the moment it would go.
/// </summary>
public static class LruSweep
{
    /// <param name="BytesBefore">The files' total size when the sweep started.</param>
    /// <param name="BytesAfter">The total left.</param>
    /// <param name="Deleted">Files deleted.</param>
    /// <param name="Kept">Files the sweep reached and had to leave in place.</param>
    public sealed record Result(long BytesBefore, long BytesAfter, int Deleted, int Kept);

    /// <summary>
    /// Deletes from <paramref name="objects"/> until the rest total no more than
    /// <paramref name="capBytes"/>. A file <paramref name="mayDelete"/> refuses, or whose deletion
    /// fails, stays; an exception out of <paramref name="mayDelete"/> ends the sweep with everything
    /// it had not deleted yet still there.
    /// </summary>
    public static async Task<Result> RunAsync(
        LocalFileStore local,
        IReadOnlyList<LocalObject> objects,
        long capBytes,
        Func<LocalObject, CancellationToken, Task<bool>> mayDelete,
        ILogger logger,
        CancellationToken ct = default)
    {
        long before = objects.Sum(o => o.Size);
        long total = before;
        int deleted = 0, kept = 0;

        foreach (var candidate in objects.OrderBy(o => o.LastUsedUtc))
        {
            if (total <= capBytes)
                break;

            ct.ThrowIfCancellationRequested();

            if (!await mayDelete(candidate, ct))
            {
                kept++;
                continue;
            }

            try
            {
                await local.DeleteObjectAsync(candidate.Key, ct);
                total -= candidate.Size;
                deleted++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "Cache sweep: {Key} could not be deleted.", candidate.Key);
                kept++;
            }
        }

        return new Result(before, total, deleted, kept);
    }

    /// <summary>
    /// A cap given in GiB as the number of bytes, or null for "never evict" (zero or below). A value
    /// that is not a number reads as <paramref name="fallbackGigabytes"/>, as an unset one does.
    /// </summary>
    public static long? CapBytes(string? value, double fallbackGigabytes)
    {
        double gigabytes = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed)
            ? parsed
            : fallbackGigabytes;

        return gigabytes > 0 ? DiskGuardOptions.GigabytesToBytes(gigabytes) : null;
    }
}
