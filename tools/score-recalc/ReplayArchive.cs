using System.IO.Compression;
using System.Net;
using LineBufferedReader = typebeat.Game.IO.LineBufferedReader;
using System.Security.Cryptography;
using typebeat.Game.Beatmaps;
using typebeat.Game.Beatmaps.Formats;
using typebeat.Game.Rulesets;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Scoring;
using typebeat.Game.Scoring.Legacy;
using typebeat.Game.Tests.Beatmaps;

namespace Typebeat.Tools.ScoreRecalc;

/// <summary>
/// Everything the recalculation needs that is not in the database: the replay bytes, and the exact
/// beatmap the run was played on.
///
/// <para>Both are fetched over PUBLIC HTTP from a running typebeat instance and cached on disk,
/// deliberately. <c>GET /api/v2/scores/{id}/replay</c> is public by design, and
/// <c>GET /beatmapsets/{id}/download</c> serves the .osz; going through them means the tool needs
/// no access to the server's file-store volume and can be run from anywhere the database is
/// reachable. Reads only, and every byte is cached, so a re-run costs nothing but the packages of
/// sets that were uploaded again since.</para>
///
/// <para>The beatmap is matched by the replay's own MD5 hash, never by beatmap id: the hash is the
/// identity contract (<c>beatmaps.checksum_md5</c>, 001_init.sql), so a set whose package was
/// re-uploaded still resolves the exact .osu the run was judged against, or resolves nothing at all
/// rather than the wrong one.</para>
/// </summary>
public sealed class ReplayArchive : IDisposable
{
    private readonly HttpClient http;
    private readonly string cacheDir;
    private readonly string siteUrl;

    /// <summary>MD5 (lowercase hex) of a final .osu -> its decoded beatmap, built lazily per package.</summary>
    private readonly Dictionary<string, IBeatmap> beatmapsByHash = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<long> scannedSets = new();

    private static readonly TypeBeatRuleset ruleset = new();

    /// <summary>How often one file is asked for before it counts as not fetched.</summary>
    private const int max_attempts = 5;

    /// <summary>
    /// After this many files in a row that could not be fetched the site is taken to be down, and the
    /// rest get one attempt each instead of a wait per file. A read limit is waited out all the same.
    /// </summary>
    private const int failures_before_giving_up = 3;

    private readonly Func<TimeSpan, CancellationToken, Task> wait;

    private int failuresInARow;
    private bool limitMentioned;

    /// <param name="handler">What answers the requests; the network when null.</param>
    /// <param name="wait">What a pause between two attempts is; a real one when null.</param>
    public ReplayArchive(string siteUrl, string cacheDir, HttpMessageHandler? handler = null, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        this.siteUrl = siteUrl.TrimEnd('/');
        this.cacheDir = cacheDir;
        this.wait = wait ?? Task.Delay;

        Directory.CreateDirectory(Path.Combine(cacheDir, "replays"));
        Directory.CreateDirectory(Path.Combine(cacheDir, "sets"));

        http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.Add("User-Agent", "typebeat-score-recalc/1");

        LyricBeatmapDecoder.Register();
    }

    /// <summary>
    /// One score's replay, from the cache or the site, decoded (<see cref="Decode"/>). Null only when
    /// the bytes are there and do not decode: a replay the site did not hand over says so in
    /// <see cref="DecodedReplay.Undelivered"/>.
    /// </summary>
    public async Task<DecodedReplay?> ReplayAsync(long scoreId, CancellationToken ct)
    {
        string path = Path.Combine(cacheDir, "replays", $"{scoreId}.osr");

        if (File.Exists(path) && new FileInfo(path).Length > 0)
            return Decode(await File.ReadAllBytesAsync(path, ct));

        var (bytes, refused) = await FetchAsync($"/api/v2/scores/{scoreId}/replay", ct);

        if (bytes is null)
            return new DecodedReplay(null, null, null, null, refused ? SkipReason.ReplayNotServed : SkipReason.ReplayNotFetched);

        await File.WriteAllBytesAsync(path, bytes, ct);
        return Decode(bytes);
    }

    /// <summary>
    /// GETs one file. No bytes means either that the site answered it has no such file for us
    /// (<c>Refused</c>, a 404) or that it could not be had: a limit, an error or no connection, each
    /// tried again first, because a run asks for more than the site's read limit allows in a minute
    /// and lasts longer than a deploy.
    /// </summary>
    private async Task<(byte[]? Bytes, bool Refused)> FetchAsync(string route, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            var pause = TimeSpan.FromSeconds(5 * attempt);
            bool again = failuresInARow < failures_before_giving_up;

            try
            {
                using var response = await http.GetAsync(siteUrl + route, ct);

                if (response.IsSuccessStatusCode)
                {
                    byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
                    failuresInARow = 0;
                    return (bytes, false);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    failuresInARow = 0;
                    return (null, true);
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    pause = RetryAfter(response);
                    again = true;

                    if (!limitMentioned)
                    {
                        limitMentioned = true;
                        Console.Error.WriteLine("The site's read limit is reached. This run waits as long as the site asks, every time.");
                    }
                }
                else if ((int)response.StatusCode < 500)
                {
                    again = false;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The client's own timeout.
            }

            if (!again || attempt == max_attempts)
            {
                failuresInARow++;
                return (null, false);
            }

            await wait(pause, ct);
        }
    }

    private static TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var asked = header?.Delta ?? header?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMinutes(1);

        return TimeSpan.FromSeconds(Math.Clamp(asked.TotalSeconds, 1, 300));
    }

    /// <summary>
    /// Pulls one set's package into the beatmap index. Cheap and idempotent; a set already scanned
    /// (or one with no downloadable package) is a no-op.
    ///
    /// <para>A set can be uploaded again after its package was cached, so a cached one that does not hold
    /// every map in <paramref name="checksums"/> (those the site has in it now) is downloaded again.
    /// The older package stays beside it, as <c>&lt;set id&gt;-&lt;md5&gt;.osz</c>, because the plays
    /// made on it can be judged from nothing else.</para>
    /// </summary>
    public async Task IndexSetAsync(long setId, IReadOnlyCollection<string> checksums, CancellationToken ct)
    {
        if (scannedSets.Contains(setId))
            return;

        string sets = Path.Combine(cacheDir, "sets");
        string path = Path.Combine(sets, $"{setId}.osz");

        foreach (string older in Directory.EnumerateFiles(sets, $"{setId}-*.osz"))
            IndexPackage(older);

        byte[]? cached = File.Exists(path) && new FileInfo(path).Length > 0 ? await File.ReadAllBytesAsync(path, ct) : null;

        if (cached is not null)
        {
            IndexPackage(path);

            if (checksums.All(beatmapsByHash.ContainsKey))
            {
                scannedSets.Add(setId);
                return;
            }
        }

        var (package, refused) = await FetchAsync($"/beatmapsets/{setId}/download", ct);

        if (package is not null && (cached is null || !cached.AsSpan().SequenceEqual(package)))
        {
            if (cached is not null)
                File.Move(path, Path.Combine(sets, $"{setId}-{Convert.ToHexStringLower(MD5.HashData(cached))}.osz"), overwrite: true);

            await File.WriteAllBytesAsync(path, package, ct);
            IndexPackage(path);
        }

        if (package is not null || refused)
            scannedSets.Add(setId);
    }

    /// <summary>Indexes every .osu inside one package file (.osz or .typb; both are zips).</summary>
    public void IndexPackage(string packagePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(packagePath);

            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                    continue;

                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);

                byte[] bytes = buffer.ToArray();
                string hash = Convert.ToHexStringLower(MD5.HashData(bytes));

                if (beatmapsByHash.ContainsKey(hash))
                    continue;

                if (DecodeOsu(bytes) is not IBeatmap decoded)
                    continue;

                // The .osu decoder has no idea what file it came from, so it leaves MD5Hash empty.
                // Stamp it here: the hash IS the beatmap's identity (beatmaps.checksum_md5), and it
                // is what a replay names its map by.
                decoded.BeatmapInfo.MD5Hash = hash;
                beatmapsByHash[hash] = decoded;
            }
        }
        catch (InvalidDataException)
        {
            // Not a readable package (a truncated download, or an HTML error page saved as .osz).
        }
    }

    /// <summary>Indexes every package in a directory, for a run against pre-downloaded files.</summary>
    public void IndexPackageDirectory(string dir)
    {
        if (!Directory.Exists(dir))
            return;

        foreach (string file in Directory.EnumerateFiles(dir).OrderBy(f => f))
        {
            if (file.EndsWith(".osz", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".typb", StringComparison.OrdinalIgnoreCase))
                IndexPackage(file);
        }
    }

    private static IBeatmap? DecodeOsu(byte[] osu)
    {
        try
        {
            using var stream = new MemoryStream(osu);
            using var reader = new LineBufferedReader(stream);
            return Decoder.GetDecoder<Beatmap>(reader).Decode(reader);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The source beatmap whose final .osu hashes to <paramref name="md5"/>, or null.</summary>
    public IBeatmap? BeatmapForHash(string md5) => beatmapsByHash.GetValueOrDefault(md5);

    public IReadOnlyCollection<string> IndexedHashes => beatmapsByHash.Keys;

    /// <summary>
    /// Decodes an .osr into the score it describes plus the PLAYABLE beatmap it was played on.
    ///
    /// <para>The .osr is self-describing: its trailing <c>LegacyReplaySoloScoreInfo</c> blob carries
    /// the mods, the statistics and maximum_statistics, the rank and the base total score exactly as
    /// the client computed them, which is byte-for-byte what the server stored
    /// (<c>ScoreEndpoints.SubmitScore</c> serializes the submitted dictionaries verbatim). That is
    /// what makes an old-rule reproduction check possible per replay, without trusting anything the
    /// tool derived.</para>
    /// </summary>
    public DecodedReplay? Decode(byte[] osr)
    {
        var decoder = new SourceScoreDecoder(this);

        Score score;

        try
        {
            using var stream = new MemoryStream(osr);
            score = decoder.Parse(stream);
        }
        catch (LegacyScoreDecoder.BeatmapNotFoundException e)
        {
            return new DecodedReplay(null, null, null, e.Hash);
        }
        catch (Exception)
        {
            return null;
        }

        string hash = score.ScoreInfo.BeatmapInfo?.MD5Hash ?? string.Empty;

        if (BeatmapForHash(hash) is not IBeatmap source)
            return new DecodedReplay(null, null, null, hash);

        // Re-derive the playable beatmap with the FINAL mod list. The decoder builds one early, off
        // the legacy mod bitfield, before the score-info blob (which is where a type!beat mod like
        // Literate actually travels) has been read; Literate changes the CELL LIST, so a playable
        // beatmap built without it would judge a different map.
        var working = new TestWorkingBeatmap(source);
        var playable = working.GetPlayableBeatmap(ruleset.RulesetInfo, score.ScoreInfo.Mods);

        return new DecodedReplay(score, playable, hash, null);
    }

    public void Dispose() => http.Dispose();

    /// <summary>
    /// <paramref name="Score"/> and <paramref name="Playable"/> are null when the beatmap could not
    /// be resolved, in which case <paramref name="MissingBeatmapHash"/> says which one was wanted, or
    /// when there are no bytes at all, in which case <paramref name="Undelivered"/> says why.
    /// </summary>
    public sealed record DecodedReplay(Score? Score, IBeatmap? Playable, string? BeatmapHash, string? MissingBeatmapHash, SkipReason Undelivered = SkipReason.None);

    /// <summary>
    /// The one abstract seam <see cref="LegacyScoreDecoder"/> leaves open: which ruleset, and where
    /// beatmaps come from. There is exactly one ruleset here, and beatmaps come from the index built
    /// out of the downloaded packages.
    /// </summary>
    private sealed class SourceScoreDecoder(ReplayArchive source) : LegacyScoreDecoder
    {
        protected override Ruleset GetRuleset(int rulesetId) => ruleset;

        protected override WorkingBeatmap GetBeatmap(string md5Hash)
        {
            if (source.BeatmapForHash(md5Hash) is not IBeatmap beatmap)
                throw new BeatmapNotFoundException(md5Hash);

            return new TestWorkingBeatmap(beatmap);
        }
    }
}
