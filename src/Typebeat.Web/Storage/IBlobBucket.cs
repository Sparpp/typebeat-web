namespace Typebeat.Web.Storage;

/// <summary>
/// A PRIVATE object bucket holding a copy of every content-addressed blob under its local key
/// (<see cref="StoreKeys.Blob"/>, <c>files/{sha256hex}</c>), so the box need not keep them all
/// (backlog 531). Not the public download bucket (<see cref="IPublicObjectStore"/>).
///
/// <para>There is deliberately no way to delete an object: the bucket is meant to carry a lock that
/// refuses deletes and overwrites, so an upload may be refused too.</para>
///
/// <para>Any call can fail with whatever the backend throws; "the object is not there" is always an
/// answer, never an exception.</para>
/// </summary>
public interface IBlobBucket
{
    /// <summary>True when a bucket is configured. Every caller gates on this first.</summary>
    bool Enabled { get; }

    /// <summary>Where the blobs are kept, for the startup log. Never a secret.</summary>
    string Description { get; }

    /// <summary>Uploads <paramref name="content"/> (seekable, read from its current position) to <paramref name="key"/>.</summary>
    Task PutAsync(string key, Stream content, CancellationToken ct = default);

    /// <summary>Copies an object into <paramref name="destination"/>. False when the bucket does not hold it.</summary>
    Task<bool> DownloadAsync(string key, Stream destination, CancellationToken ct = default);

    /// <summary>An object's size in bytes, or null when the bucket does not hold it.</summary>
    Task<long?> StatAsync(string key, CancellationToken ct = default);

    /// <summary>The size of every object whose key starts with <paramref name="prefix"/>.</summary>
    Task<IReadOnlyDictionary<string, long>> ListAsync(string prefix, CancellationToken ct = default);
}

/// <summary>The off state: every blob stays on the box.</summary>
public sealed class DisabledBlobBucket(string reason) : IBlobBucket
{
    public bool Enabled => false;

    public string Description => "kept on this disk only (private bucket " + reason + ")";

    public Task PutAsync(string key, Stream content, CancellationToken ct = default) => throw disabled();

    public Task<bool> DownloadAsync(string key, Stream destination, CancellationToken ct = default) => throw disabled();

    public Task<long?> StatAsync(string key, CancellationToken ct = default) => throw disabled();

    public Task<IReadOnlyDictionary<string, long>> ListAsync(string prefix, CancellationToken ct = default) => throw disabled();

    private static InvalidOperationException disabled() => new("The blob bucket is disabled.");
}

/// <summary>
/// A stored file could not be read, or looked for, because the bucket holding it failed: not the
/// same thing as <see cref="FileNotFoundException"/>, which says there is no such file.
/// </summary>
public sealed class BlobUnavailableException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>The private bucket's configuration: on when all four keys are set.</summary>
public sealed class BlobBucketOptions
{
    public const string EndpointKey = "TYPEBEAT_BLOBS_R2_ENDPOINT";
    public const string BucketKey = "TYPEBEAT_BLOBS_R2_BUCKET";
    public const string AccessKeyIdKey = "TYPEBEAT_BLOBS_R2_ACCESS_KEY_ID";
    public const string SecretAccessKeyKey = "TYPEBEAT_BLOBS_R2_SECRET_ACCESS_KEY";

    public required string Endpoint { get; init; }
    public required string Bucket { get; init; }
    public required string AccessKeyId { get; init; }
    public required string SecretAccessKey { get; init; }

    /// <summary>The options, or null with the reason there are none.</summary>
    public static BlobBucketOptions? FromConfiguration(IConfiguration config, out string reason)
    {
        string[] keys = [EndpointKey, BucketKey, AccessKeyIdKey, SecretAccessKeyKey];
        string[] missing = keys.Where(k => string.IsNullOrWhiteSpace(config[k])).ToArray();

        if (missing.Length == keys.Length)
        {
            reason = "not configured";
            return null;
        }

        if (missing.Length > 0)
        {
            reason = "incomplete, missing " + string.Join(", ", missing);
            return null;
        }

        // A bad address would otherwise only show as a crash on startup.
        if (!Uri.TryCreate(config[EndpointKey]!.Trim(), UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("https" or "http"))
        {
            reason = "refused, " + EndpointKey + " is not a URL";
            return null;
        }

        string bucket = config[BucketKey]!.Trim();

        // The public bucket serves an object to anyone who knows its key.
        if (string.Equals(bucket, config[PublicObjectStoreOptions.BucketKey]?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            reason = "refused, " + BucketKey + " names the public one";
            return null;
        }

        reason = "";

        return new BlobBucketOptions
        {
            Endpoint = config[EndpointKey]!.Trim(),
            Bucket = bucket,
            AccessKeyId = config[AccessKeyIdKey]!.Trim(),
            SecretAccessKey = config[SecretAccessKeyKey]!.Trim(),
        };
    }
}
