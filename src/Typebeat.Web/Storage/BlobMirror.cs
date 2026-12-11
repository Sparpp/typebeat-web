using System.Security.Cryptography;
using Typebeat.Web.Ops;

namespace Typebeat.Web.Storage;

/// <summary>
/// Uploads the stored blobs to the private bucket: compares the two in full after the startup sweeps
/// and every six hours, and takes newly written ones as they come. Whatever fails stays in line and
/// is tried again. Returns at once when no bucket is configured.
/// </summary>
public sealed class BlobMirror(
    LocalFileStore local,
    IBlobBucket bucket,
    BlobMirrorState state,
    StartupSweepGate startup,
    ILogger<BlobMirror> logger) : BackgroundService
{
    public const string Prefix = "files/";

    private static readonly TimeSpan full_check_interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan retry_delay = TimeSpan.FromMinutes(5);

    /// <summary>This many failures running mean the bucket is the problem, not the files.</summary>
    private const int failures_in_a_row = 3;

    /// <summary>The hash a local file's key names, or null for a file that is not a blob.</summary>
    public static byte[]? HashOf(string key)
        => key.Length == Prefix.Length + 64
           && key.StartsWith(Prefix, StringComparison.Ordinal)
           && key.AsSpan(Prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0
            ? Convert.FromHexString(key.AsSpan(Prefix.Length))
            : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!bucket.Enabled)
            return;

        await Task.Yield();

        try
        {
            await startup.Completed.WaitAsync(stoppingToken);

            long nextCheck = Environment.TickCount64;

            while (true)
            {
                bool healthy = true;

                if (Environment.TickCount64 >= nextCheck)
                {
                    healthy = await CheckAsync(stoppingToken);

                    if (healthy)
                        nextCheck = Environment.TickCount64 + (long)full_check_interval.TotalMilliseconds;
                }

                healthy &= await UploadPendingAsync(stoppingToken);

                if (healthy)
                    await state.WaitForWorkAsync(TimeSpan.FromMilliseconds(Math.Max(0, nextCheck - Environment.TickCount64)), stoppingToken);
                else
                    await Task.Delay(retry_delay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Compares the bucket with the disk and puts in line every local blob it lacks, or holds at
    /// another size. False when it could not.
    /// </summary>
    public async Task<bool> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            var inBucket = await bucket.ListAsync(Prefix, ct);
            var blobs = local.List(Prefix).Where(o => HashOf(o.Key) != null).ToList();

            foreach (var blob in blobs)
            {
                if (!inBucket.TryGetValue(blob.Key, out long size) || size != blob.Size)
                    state.Enqueue(blob.Key);
            }

            state.Checked(inBucket.Count, DateTimeOffset.UtcNow);

            logger.LogInformation("Blob mirror: {Local} blob(s) on this disk, {Mirrored} in the bucket, {Pending} to upload.",
                blobs.Count, inBucket.Count, state.Pending);

            return true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            state.Failed("full check", e);
            logger.LogWarning(e, "Blob mirror: the bucket and the disk could not be compared.");
            return false;
        }
    }

    /// <summary>Uploads everything in line. False when something failed and is still there.</summary>
    public async Task<bool> UploadPendingAsync(CancellationToken ct = default)
    {
        bool allDone = true;
        int inARow = 0;

        foreach (string key in state.PendingKeys())
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                state.Done(key, uploaded: await uploadAsync(key, ct));
                inARow = 0;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                state.UploadFailed(key, e);
                logger.LogWarning(e, "Blob mirror: {Key} was not uploaded.", key);
                allDone = false;

                if (++inARow == failures_in_a_row)
                    break;
            }
        }

        return allDone;
    }

    /// <summary>Uploads one blob. False when there was nothing to do: the bucket holds it already, or the disk no longer does.</summary>
    private async Task<bool> uploadAsync(string key, CancellationToken ct)
    {
        await using var content = local.OpenUnrecorded(key);

        if (content == null || await bucket.StatAsync(key, ct) == content.Length)
            return false;

        // Checked before it goes up: a bucket lock would keep a damaged copy for good.
        if (StoreKeys.Blob(await SHA256.HashDataAsync(content, ct)) != key)
            throw new InvalidDataException($"The local copy of {key} is not the file its name says.");

        content.Position = 0;
        await bucket.PutAsync(key, content, ct);

        return true;
    }
}
