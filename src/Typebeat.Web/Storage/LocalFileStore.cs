namespace Typebeat.Web.Storage;

/// <summary>One stored file, as a cache sweep sees it (<see cref="LocalFileStore.List"/>).</summary>
/// <param name="LastUsedUtc">The file's modification time: when it was written, or last opened (to the hour).</param>
public sealed record LocalObject(string Key, long Size, DateTime LastUsedUtc);

/// <summary>
/// <see cref="IFileStore"/> on the local filesystem, rooted at the TYPEBEAT_FILE_ROOT config key
/// (prod: the /data volume; dev default: ./data). Keys map 1:1 to relative paths, so the on-disk
/// layout mirrors the future R2 bucket exactly (files/{sha256hex}, covers/..., previews/...,
/// packages/..., downloads/...). Writes go through a temp file + atomic move so a crashed upload
/// never leaves a half-written object at a live key.
///
/// <para>Opening an object under a cached prefix (<see cref="cached_prefixes"/>) moves its file's
/// modification time up to now, at most once an hour per file, which is what the cache sweeps read
/// as "last used" (<see cref="LruSweep"/>). Never the access time: the volume may not keep one.</para>
/// </summary>
public sealed class LocalFileStore : IFileStore
{
    public const string RootConfigKey = "TYPEBEAT_FILE_ROOT";
    public const string DefaultRoot = "./data";

    /// <summary>The prefixes whose files record their last use.</summary>
    private static readonly string[] cached_prefixes = ["packages/", "files/"];

    /// <summary>A file used again within this long of its recorded use is not touched again.</summary>
    private static readonly TimeSpan use_resolution = TimeSpan.FromHours(1);

    private readonly string root;

    public LocalFileStore(string root)
    {
        this.root = Path.GetFullPath(root);
        Directory.CreateDirectory(this.root);
    }

    public static LocalFileStore FromConfiguration(IConfiguration config)
    {
        string? configured = config[RootConfigKey];
        return new LocalFileStore(string.IsNullOrEmpty(configured) ? DefaultRoot : configured);
    }

    public Task<bool> WriteBlobIfAbsentAsync(byte[] sha256, Stream content, CancellationToken ct = default)
        => writeIfAbsentAsync(StoreKeys.Blob(sha256), content, ct);

    public Task<bool> BlobExistsAsync(byte[] sha256, CancellationToken ct = default)
        => Task.FromResult(File.Exists(resolve(StoreKeys.Blob(sha256))));

    public Task<Stream> OpenBlobReadAsync(byte[] sha256, CancellationToken ct = default)
    {
        string key = StoreKeys.Blob(sha256);

        return Task.FromResult(openUsed(key)
                               ?? throw new FileNotFoundException($"Blob {Convert.ToHexStringLower(sha256)} is not stored.", resolve(key)));
    }

    public async Task WriteObjectAsync(string key, Stream content, CancellationToken ct = default)
    {
        string path = resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await content.CopyToAsync(file, ct);

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    public Task<bool> ObjectExistsAsync(string key, CancellationToken ct = default)
        => Task.FromResult(File.Exists(resolve(key)));

    public Task<Stream?> OpenObjectReadAsync(string key, CancellationToken ct = default)
        => Task.FromResult(openUsed(key));

    /// <summary>
    /// Opens an object without recording a use, for maintenance that reads every file (an upload of
    /// the whole store must not make every file look freshly used). Null when it does not exist.
    /// </summary>
    public Stream? OpenUnrecorded(string key) => openRead(resolve(key));

    /// <summary>Every object under <paramref name="prefix"/> ("packages/"), writes in progress left out.</summary>
    public IReadOnlyList<LocalObject> List(string prefix)
    {
        var directory = new DirectoryInfo(Path.Combine(root, prefix.TrimEnd('/')));

        if (!directory.Exists)
            return [];

        var objects = new List<LocalObject>();

        foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (file.Name.EndsWith(".tmp", StringComparison.Ordinal))
                continue;

            try
            {
                objects.Add(new LocalObject(
                    Path.GetRelativePath(root, file.FullName).Replace(Path.DirectorySeparatorChar, '/'),
                    file.Length, file.LastWriteTimeUtc));
            }
            catch (FileNotFoundException)
            {
                // Deleted or replaced since the directory was read.
            }
        }

        return objects;
    }

    public Task DeleteObjectAsync(string key, CancellationToken ct = default)
    {
        try
        {
            File.Delete(resolve(key));
        }
        catch (DirectoryNotFoundException)
        {
            // Contract: no-op when the object is absent. File.Delete already no-ops on a missing
            // file when its parent directory exists, but throws DirectoryNotFoundException when
            // the directory itself is missing; that's "absent" too, not an error.
        }

        return Task.CompletedTask;
    }

    private async Task<bool> writeIfAbsentAsync(string key, Stream content, CancellationToken ct)
    {
        string path = resolve(key);

        // Blobs are immutable: same key == same bytes, so an existing file is already correct.
        if (File.Exists(path))
            return false;

        await WriteObjectAsync(key, content, ct);
        return true;
    }

    private Stream? openUsed(string key)
    {
        string path = resolve(key);
        var stream = openRead(path);

        if (stream != null && cached_prefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal)))
            recordUse(path);

        return stream;
    }

    /// <summary>Opens a file, or null when it is absent, including one a cache sweep deletes between the two calls.</summary>
    private static Stream? openRead(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void recordUse(string path)
    {
        try
        {
            var now = DateTime.UtcNow;

            if (now - File.GetLastWriteTimeUtc(path) >= use_resolution)
                File.SetLastWriteTimeUtc(path, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A use that could not be recorded costs at worst an early eviction, never the read.
        }
    }

    /// <summary>
    /// Maps a store key to an absolute path under the root, rejecting anything that would
    /// escape it (defense in depth; keys are server-generated, never user input).
    /// </summary>
    private string resolve(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Contains('\\') || Path.IsPathRooted(key))
            throw new ArgumentException($"Invalid store key '{key}'.", nameof(key));

        string full = Path.GetFullPath(Path.Combine(root, key));

        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException($"Store key '{key}' escapes the file root.", nameof(key));

        return full;
    }
}
