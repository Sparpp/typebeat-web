using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Songs;

/// <param name="Folder">Where the list is kept.</param>
/// <param name="Source">The folder on the web it is fetched from, or null to use only what is in <paramref name="Folder"/>.</param>
public sealed record SongCatalogueOptions(string Folder, Uri? Source)
{
    public const string SourceKey = "TYPEBEAT_SONG_LIST_URL";

    public static SongCatalogueOptions FromConfiguration(IConfiguration config)
        => new(Path.Combine(OpsEndpoints.FileRoot(config), "song-catalogue"),
            Uri.TryCreate(config[SourceKey]?.TrimEnd('/') + '/', UriKind.Absolute, out var source) && source.Scheme == Uri.UriSchemeHttps ? source : null);
}

/// <summary>
/// Keeps the outside song list (<see cref="SongCatalogue"/>) on this server: opens the one it has at start, and once a day
/// fetches the published one if it changed. <c>.github/workflows/song-catalogue.yml</c> builds and publishes it every
/// week. Without a list the site works as it does with one, but only offers songs the game has maps of.
/// </summary>
public sealed class SongCatalogueService(SongCatalogueOptions options, DiskGuard disk, IHttpClientFactory httpClients, ILogger<SongCatalogueService> logger)
    : BackgroundService
{
    private static readonly TimeSpan check_every = TimeSpan.FromDays(1);
    private static readonly TimeSpan retry_after = TimeSpan.FromHours(1);
    private static readonly TimeSpan longest_download = TimeSpan.FromHours(1);

    /// <summary>How long a list that was replaced stays open for the searches still reading it.</summary>
    private static readonly TimeSpan close_after = TimeSpan.FromMinutes(1);

    private volatile SongCatalogue? current;

    /// <summary>The list in use, or null while there is none.</summary>
    public SongCatalogue? Current
    {
        get => current;
        set => current = value;
    }

    private string path => Path.Combine(options.Folder, SongCatalogue.FileName);

    /// <summary>Which published file <see cref="path"/> is, as its server names it.</summary>
    private string tagPath => path + ".etag";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        if (File.Exists(path))
        {
            try
            {
                use(SongCatalogue.Open(path));
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Song list: the file here cannot be read and will be fetched again.");
            }
        }

        while (options.Source is not null && !stoppingToken.IsCancellationRequested)
        {
            bool checkedNow = await UpdateAsync(stoppingToken);

            try
            {
                await Task.Delay(checkedNow ? check_every : retry_after, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Fetches the published list if it is not the one here. False when it could not.</summary>
    public async Task<bool> UpdateAsync(CancellationToken ct = default)
    {
        string partial = path + ".partial";

        try
        {
            // The list takes over a gigabyte, twice that while it is replaced.
            if (disk.Current.Level is not (DiskLevel.Normal or DiskLevel.Unknown))
            {
                logger.LogWarning("Song list: not fetched, the disk is too full.");
                return false;
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(longest_download);

            using var client = httpClients.CreateClient();
            client.Timeout = Timeout.InfiniteTimeSpan;

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(options.Source!, SongCatalogue.FileName + ".gz"));

            if (current is not null && File.Exists(tagPath) && EntityTagHeaderValue.TryParse(await File.ReadAllTextAsync(tagPath, ct), out var tag))
                request.Headers.IfNoneMatch.Add(tag);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);

            if (response.StatusCode == HttpStatusCode.NotModified)
                return true;

            response.EnsureSuccessStatusCode();
            Directory.CreateDirectory(options.Folder);

            await using (var unpacked = new GZipStream(await response.Content.ReadAsStreamAsync(limit.Token), CompressionMode.Decompress))
            await using (var file = File.Create(partial))
                await unpacked.CopyToAsync(file, limit.Token);

            var list = SongCatalogue.Open(partial);
            File.Delete(tagPath);

            // Windows does not move a file over one that is still open, as the list in use is, but lets go of its name.
            if (OperatingSystem.IsWindows())
                File.Delete(path);

            File.Move(partial, path, overwrite: true);

            if (response.Headers.ETag is { } published)
                await File.WriteAllTextAsync(tagPath, published.ToString(), ct);

            use(list);
            return true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Song list: could not be fetched, trying again in an hour.");
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (File.Exists(partial))
                File.Delete(partial);
        }
    }

    private void use(SongCatalogue list)
    {
        var before = current;
        current = list;
        logger.LogInformation("Song list: {Songs} titles, MusicBrainz's data of {Date:yyyy-MM-dd}.", list.SongCount, list.MadeAt);

        if (before is not null)
            _ = Task.Delay(close_after).ContinueWith(_ => before.Dispose(), TaskScheduler.Default);
    }
}
