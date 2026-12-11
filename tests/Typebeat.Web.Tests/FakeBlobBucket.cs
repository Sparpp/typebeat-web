using System.Collections.Concurrent;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests;

/// <summary>An in-memory <see cref="IBlobBucket"/> that counts its calls and can be told to fail.</summary>
public sealed class FakeBlobBucket : IBlobBucket
{
    private int calls;
    private int downloads;

    public bool Enabled => true;

    public string Description => "fake bucket";

    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

    /// <summary>Every call of any kind, failed ones included.</summary>
    public int Calls => calls;

    public int Downloads => downloads;

    /// <summary>When set, every call fails.</summary>
    public bool Down { get; set; }

    /// <summary>When set, the bucket refuses to replace an object, as a bucket lock does.</summary>
    public bool Locked { get; set; }

    public TimeSpan DownloadDelay { get; set; }

    public async Task PutAsync(string key, Stream content, CancellationToken ct = default)
    {
        called();

        if (Locked && Objects.ContainsKey(key))
            throw new InvalidOperationException("the object is locked");

        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        Objects[key] = buffer.ToArray();
    }

    public async Task<bool> DownloadAsync(string key, Stream destination, CancellationToken ct = default)
    {
        called();
        Interlocked.Increment(ref downloads);
        await Task.Delay(DownloadDelay, ct);

        if (!Objects.TryGetValue(key, out byte[]? bytes))
            return false;

        await destination.WriteAsync(bytes, ct);
        return true;
    }

    public Task<long?> StatAsync(string key, CancellationToken ct = default)
    {
        called();
        return Task.FromResult(Objects.TryGetValue(key, out byte[]? bytes) ? (long?)bytes.LongLength : null);
    }

    public Task<IReadOnlyDictionary<string, long>> ListAsync(string prefix, CancellationToken ct = default)
    {
        called();
        return Task.FromResult<IReadOnlyDictionary<string, long>>(Objects
            .Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(o => o.Key, o => o.Value.LongLength));
    }

    private void called()
    {
        Interlocked.Increment(ref calls);

        if (Down)
            throw new HttpRequestException("fake bucket unreachable");
    }
}
