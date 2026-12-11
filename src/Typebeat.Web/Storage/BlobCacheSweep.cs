using Dapper;
using Typebeat.Web.Data;
using Typebeat.Web.Ops;

namespace Typebeat.Web.Storage;

/// <summary>
/// Keeps the local blobs under <see cref="CapKey"/>, hourly, once the private bucket holds a copy.
/// With the cap unset, zero or below it never runs, and the bucket is only a mirror.
///
/// <para>A blob goes only when the bucket says, at that moment, that it holds it at the same size.
/// Never one under 1 MiB and never a .osu file (the startup sweeps and /play read those all the
/// time), nor one uploaded in the last day.</para>
/// </summary>
public sealed class BlobCacheSweep(
    Db db,
    LocalFileStore local,
    IBlobBucket bucket,
    BlobMirrorState state,
    StartupSweepGate startup,
    IConfiguration config,
    ILogger<BlobCacheSweep> logger) : BackgroundService
{
    public const string CapKey = "TYPEBEAT_BLOB_CACHE_GB";

    public const long SmallestEvicted = 1024 * 1024;

    public static readonly TimeSpan NewFor = TimeSpan.FromDays(1);

    private static readonly TimeSpan interval = TimeSpan.FromHours(1);

    /// <summary>The cap in bytes, or null for "never evict".</summary>
    public static long? CapBytes(IConfiguration config) => LruSweep.CapBytes(config[CapKey], fallbackGigabytes: 0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!bucket.Enabled || CapBytes(config) is not { } capBytes)
            return;

        await Task.Yield();

        try
        {
            await startup.Completed.WaitAsync(stoppingToken);

            using var timer = new PeriodicTimer(interval);

            do
            {
                try
                {
                    await RunOnceAsync(db, local, bucket, capBytes, DateTimeOffset.UtcNow, logger, stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    state.Failed("eviction", e);
                    logger.LogWarning(e, "Blob cache: the sweep stopped early.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One sweep. A bucket that cannot answer ends it there and then.</summary>
    public static async Task<LruSweep.Result> RunOnceAsync(
        Db db, LocalFileStore local, IBlobBucket bucket, long capBytes, DateTimeOffset now, ILogger logger, CancellationToken ct = default)
    {
        var stored = local.List(BlobMirror.Prefix);
        long total = stored.Sum(o => o.Size);

        if (total <= capBytes)
            return new LruSweep.Result(total, total, 0, 0);

        byte[][] candidates = stored.Where(o => o.Size >= SmallestEvicted).Select(o => BlobMirror.HashOf(o.Key)).OfType<byte[]>().ToArray();
        Dictionary<string, (DateTime UploadedAt, bool IsOsu)> known;

        await using (var conn = await db.OpenAsync(ct))
        {
            known = (await conn.QueryAsync<(byte[] Sha256, DateTime UploadedAt, bool IsOsu)>(
                    """
                    SELECT f.sha256 AS Sha256,
                           f.first_seen_at AS UploadedAt,
                           EXISTS (SELECT 1 FROM version_files vf WHERE vf.sha256 = f.sha256 AND lower(vf.filename) LIKE '%.osu') AS IsOsu
                    FROM files f
                    WHERE f.sha256 = ANY(@candidates)
                    """,
                    new { candidates }))
                .ToDictionary(r => StoreKeys.Blob(r.Sha256), r => (r.UploadedAt, r.IsOsu));
        }

        var result = await LruSweep.RunAsync(local, stored, capBytes, mayGo, logger, ct);

        logger.LogInformation("Blob cache: {Deleted} blob(s) evicted, {Before} GiB down to {After} GiB.",
            result.Deleted, DiskGuard.Gib(result.BytesBefore), DiskGuard.Gib(result.BytesAfter));

        return result;

        async Task<bool> mayGo(LocalObject blob, CancellationToken token)
        {
            if (blob.Size < SmallestEvicted || BlobMirror.HashOf(blob.Key) == null)
                return false;

            // One the database does not know (an upload in progress, or one that was rolled back) is
            // as old as its file.
            var (uploadedAt, isOsu) = known.TryGetValue(blob.Key, out var row) ? row : (blob.LastUsedUtc, false);

            if (isOsu || now.UtcDateTime - uploadedAt < NewFor)
                return false;

            return await bucket.StatAsync(blob.Key, token) == blob.Size;
        }
    }
}
