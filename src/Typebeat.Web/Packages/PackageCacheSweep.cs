using Dapper;
using Typebeat.Web.Data;
using Typebeat.Web.Ops;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// Keeps the assembled packages under <see cref="CapKey"/> (2 GiB by default; zero or below never
/// evicts): after the startup sweeps, whenever a package has been added, and hourly.
///
/// <para>A package goes only when it can be made again: a set version names it, and every blob in
/// that version's manifest is stored.</para>
/// </summary>
public sealed class PackageCacheSweep(
    Db db,
    LocalFileStore local,
    IFileStore fileStore,
    PackageCache packages,
    StartupSweepGate startup,
    IConfiguration config,
    ILogger<PackageCacheSweep> logger) : BackgroundService
{
    public const string CapKey = "TYPEBEAT_PACKAGE_CACHE_GB";
    public const double DefaultCapGb = 2;

    public const string Prefix = "packages/";

    private static readonly TimeSpan interval = TimeSpan.FromHours(1);

    /// <summary>The least time between two sweeps, so a run of uploads or rebuilds costs one.</summary>
    private static readonly TimeSpan spacing = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        if (LruSweep.CapBytes(config[CapKey], DefaultCapGb) is not { } capBytes)
        {
            logger.LogInformation("Package cache: no cap, packages are never evicted.");
            return;
        }

        logger.LogInformation("Package cache: capped at {Cap} GiB.", DiskGuard.Gib(capBytes));

        try
        {
            await startup.Completed.WaitAsync(stoppingToken);

            while (true)
            {
                try
                {
                    await RunOnceAsync(db, local, fileStore, capBytes, logger, stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(e, "Package cache: the sweep failed.");
                }

                await Task.Delay(spacing, stoppingToken);
                await packages.WaitForSweepRequestAsync(interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One sweep.</summary>
    public static async Task<LruSweep.Result> RunOnceAsync(
        Db db, LocalFileStore local, IFileStore fileStore, long capBytes, ILogger logger, CancellationToken ct = default)
    {
        var stored = local.List(Prefix);
        long total = stored.Sum(o => o.Size);

        if (total <= capBytes)
            return new LruSweep.Result(total, total, 0, 0);

        ILookup<string, byte[]?> manifests;

        await using (var conn = await db.OpenAsync(ct))
        {
            manifests = (await conn.QueryAsync<(string Key, byte[]? Sha256)>(
                    """
                    SELECT v.package_key AS Key, vf.sha256 AS Sha256
                    FROM set_versions v
                    LEFT JOIN version_files vf ON vf.version_id = v.id
                    WHERE v.package_key = ANY(@keys)
                    """,
                    new { keys = stored.Select(o => o.Key).ToArray() }))
                .ToLookup(r => r.Key, r => r.Sha256);
        }

        var result = await LruSweep.RunAsync(local, stored, capBytes, rebuildable, logger, ct);

        logger.LogInformation("Package cache: {Deleted} package(s) evicted, {Before} GiB down to {After} GiB; {Kept} had to stay.",
            result.Deleted, DiskGuard.Gib(result.BytesBefore), DiskGuard.Gib(result.BytesAfter), result.Kept);

        return result;

        async Task<bool> rebuildable(LocalObject package, CancellationToken token)
        {
            // No version names it: an upload still in progress, or a stray. Not this sweep's to take.
            if (!manifests.Contains(package.Key))
                return false;

            foreach (byte[]? sha256 in manifests[package.Key])
            {
                if (sha256 == null || !await fileStore.BlobExistsAsync(sha256, token))
                {
                    logger.LogWarning("Package cache: {Key} is kept, a file it is made of is not stored.", package.Key);
                    return false;
                }
            }

            return true;
        }
    }
}
