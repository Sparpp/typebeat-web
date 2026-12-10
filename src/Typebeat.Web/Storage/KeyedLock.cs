namespace Typebeat.Web.Storage;

/// <summary>One lock per key, kept only while somebody holds it or waits for it.</summary>
public sealed class KeyedLock
{
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    /// <summary>Waits for <paramref name="key"/>; disposing the result lets the next caller in.</summary>
    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct = default)
    {
        Entry? entry;

        lock (entries)
        {
            if (!entries.TryGetValue(key, out entry))
                entries[key] = entry = new Entry();

            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(ct);
        }
        catch
        {
            leave(key, entry);
            throw;
        }

        return new Holder(this, key, entry);
    }

    private void leave(string key, Entry entry)
    {
        lock (entries)
        {
            if (--entry.Users == 0)
                entries.Remove(key);
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private sealed class Holder(KeyedLock owner, string key, Entry entry) : IDisposable
    {
        public void Dispose()
        {
            entry.Gate.Release();
            owner.leave(key, entry);
        }
    }
}
