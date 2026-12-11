using System.Collections.Concurrent;
using Amazon.Runtime;

namespace Typebeat.Web.Storage;

/// <summary>
/// The blobs still to be uploaded to the private bucket, and how that is going: what
/// <see cref="MirroredFileStore"/> adds to, <see cref="BlobMirror"/> works through and
/// GET /api/v2/ops/disk reports.
/// </summary>
public sealed class BlobMirrorState
{
    /// <summary>Each key waiting, with how many times its upload has failed.</summary>
    private readonly ConcurrentDictionary<string, int> pending = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim added = new(0, 1);
    private readonly object gate = new();

    private int mirrored;
    private DateTimeOffset? lastFullCheckAt;
    private (string What, DateTimeOffset At)? lastError;

    /// <summary>When the bucket and the disk were last compared in full. Null until the first time.</summary>
    public DateTimeOffset? LastFullCheckAt
    {
        get
        {
            lock (gate)
                return lastFullCheckAt;
        }
    }

    /// <summary>The last thing that failed and when, kept after it stops failing. Never names a key or a secret.</summary>
    public (string What, DateTimeOffset At)? LastError
    {
        get
        {
            lock (gate)
                return lastError;
        }
    }

    /// <summary>How many blobs the bucket holds, as of the last full check and the uploads since. Null before the first check.</summary>
    public int? Mirrored => LastFullCheckAt == null ? null : Volatile.Read(ref mirrored);

    /// <summary>How many blobs it is known not to hold yet. Null before the first check: nobody has looked.</summary>
    public int? Pending => LastFullCheckAt == null ? null : pending.Count;

    public void Enqueue(string key)
    {
        pending.TryAdd(key, 0);

        if (added.CurrentCount > 0)
            return;

        try
        {
            added.Release();
        }
        catch (SemaphoreFullException)
        {
            // Another blob arrived at the same moment; the mirror takes both.
        }
    }

    /// <summary>Every key waiting, those that have failed least first, so one that never succeeds cannot hold up the rest.</summary>
    public IReadOnlyList<string> PendingKeys() => pending.ToArray().OrderBy(p => p.Value).Select(p => p.Key).ToList();

    public Task WaitForWorkAsync(TimeSpan longest, CancellationToken ct) => added.WaitAsync(longest, ct);

    /// <summary>Nothing is left to do for this key. <paramref name="uploaded"/> when that is because it was uploaded just now.</summary>
    public void Done(string key, bool uploaded)
    {
        pending.TryRemove(key, out _);

        if (uploaded)
            Interlocked.Increment(ref mirrored);
    }

    /// <summary>The key's upload failed. It stays in line.</summary>
    public void UploadFailed(string key, Exception e)
    {
        pending.AddOrUpdate(key, 1, (_, failures) => failures + 1);
        Failed("upload", e);
    }

    public void Failed(string operation, Exception e)
    {
        lock (gate)
            lastError = ($"{operation} failed: {describe(e)}", DateTimeOffset.UtcNow);
    }

    public void Checked(int inBucket, DateTimeOffset at)
    {
        Interlocked.Exchange(ref mirrored, inBucket);

        lock (gate)
            lastFullCheckAt = at;
    }

    /// <summary>What kind of failure it was. A message can name an object or echo a request, so those only go to the log.</summary>
    private static string describe(Exception e) => e switch
    {
        BlobUnavailableException { InnerException: { } inner } => describe(inner),
        AmazonServiceException s => $"{(int)s.StatusCode} {s.ErrorCode}",
        InvalidDataException => "the bytes do not match the file's name",
        _ => e.GetType().Name,
    };
}
