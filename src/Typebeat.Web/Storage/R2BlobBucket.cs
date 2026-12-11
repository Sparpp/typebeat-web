using System.Net;
using Amazon.S3;
using Amazon.S3.Model;

namespace Typebeat.Web.Storage;

/// <summary><see cref="IBlobBucket"/> on a private Cloudflare R2 bucket through its S3 API.</summary>
public sealed class R2BlobBucket(BlobBucketOptions options) : IBlobBucket, IDisposable
{
    /// <summary>The longest any one call may take, retries included: the SDK's own limits do not cover a transfer that stalls.</summary>
    private static readonly TimeSpan call_timeout = TimeSpan.FromMinutes(5);

    private readonly IAmazonS3 client = R2Client.Create(options.Endpoint, options.AccessKeyId, options.SecretAccessKey);

    public bool Enabled => true;

    public string Description => $"mirrored to the private R2 bucket '{options.Bucket}' at {options.Endpoint}";

    public Task PutAsync(string key, Stream content, CancellationToken ct = default)
        => boundedAsync(ct, token => client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = options.Bucket,
            Key = key,
            InputStream = content,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            ContentType = "application/octet-stream",
            UseChunkEncoding = false,
        }, token));

    public Task<bool> DownloadAsync(string key, Stream destination, CancellationToken ct = default)
        => boundedAsync(ct, async token =>
        {
            try
            {
                using var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = options.Bucket, Key = key }, token);
                await response.ResponseStream.CopyToAsync(destination, token);
                return true;
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound && e.ErrorCode == "NoSuchKey")
            {
                // Only the object's own absence: a bucket that does not exist is a 404 too.
                return false;
            }
        });

    public Task<long?> StatAsync(string key, CancellationToken ct = default)
        => boundedAsync<long?>(ct, async token =>
        {
            try
            {
                return (await client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = options.Bucket, Key = key }, token)).ContentLength;
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<IReadOnlyDictionary<string, long>> ListAsync(string prefix, CancellationToken ct = default)
        => boundedAsync<IReadOnlyDictionary<string, long>>(ct, async token =>
        {
            var objects = new Dictionary<string, long>(StringComparer.Ordinal);
            var request = new ListObjectsV2Request { BucketName = options.Bucket, Prefix = prefix };

            while (true)
            {
                var page = await client.ListObjectsV2Async(request, token);

                foreach (var o in page.S3Objects ?? [])
                    objects[o.Key] = o.Size ?? 0;

                if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextContinuationToken))
                    return objects;

                request.ContinuationToken = page.NextContinuationToken;
            }
        });

    public void Dispose() => client.Dispose();

    private static async Task<T> boundedAsync<T>(CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(call_timeout);
        return await call(bounded.Token);
    }
}
