using System.Globalization;

namespace Typebeat.Web.Storage;

/// <summary>Builds and registers the file store: the local disk, with the private bucket behind its blobs when there is one (backlog 531).</summary>
public static class FileStores
{
    /// <summary>The configured private bucket, or the disabled one (with the reason it is off).</summary>
    public static IBlobBucket BucketFromConfiguration(IConfiguration config)
    {
        var options = BlobBucketOptions.FromConfiguration(config, out string reason);
        return options == null ? new DisabledBlobBucket(reason) : new R2BlobBucket(options);
    }

    /// <summary>
    /// With no bucket configured <see cref="IFileStore"/> IS the <see cref="LocalFileStore"/>, and
    /// the two hosted services return at once.
    /// </summary>
    public static IServiceCollection AddFileStore(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(_ => LocalFileStore.FromConfiguration(config));
        services.AddSingleton(_ => BucketFromConfiguration(config));
        services.AddSingleton<BlobMirrorState>();

        services.AddSingleton<IFileStore>(sp =>
        {
            var local = sp.GetRequiredService<LocalFileStore>();
            var bucket = sp.GetRequiredService<IBlobBucket>();

            return bucket.Enabled
                ? new MirroredFileStore(local, bucket, sp.GetRequiredService<BlobMirrorState>(), sp.GetRequiredService<DiskGuard>())
                : local;
        });

        services.AddHostedService<BlobMirror>();
        services.AddHostedService<BlobCacheSweep>();

        return services;
    }

    /// <summary>Where the blobs are kept, for the startup log. Never a secret.</summary>
    public static string Describe(IBlobBucket bucket, IConfiguration config)
    {
        if (!bucket.Enabled)
            return bucket.Description;

        return bucket.Description + (BlobCacheSweep.CapBytes(config) is { } cap
            ? $", this disk keeps at most {DiskGuard.Gib(cap)} GiB of them"
            : ", this disk keeps them all");
    }

    /// <summary>The <c>blobs</c> part of GET /api/v2/ops/disk. Pure, so it is testable without a host.</summary>
    public static object Readout(IBlobBucket bucket, IConfiguration config, BlobMirrorState state, int onThisDisk) => new
    {
        mode = !bucket.Enabled ? "off" : BlobCacheSweep.CapBytes(config) == null ? "mirror" : "evict",
        local = onThisDisk,
        mirrored = state.Mirrored,
        pending = state.Pending,
        lastFullCheckAt = stamp(state.LastFullCheckAt),
        lastError = state.LastError?.What,
        lastErrorAt = stamp(state.LastError?.At),
    };

    private static string? stamp(DateTimeOffset? at) => at?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}
