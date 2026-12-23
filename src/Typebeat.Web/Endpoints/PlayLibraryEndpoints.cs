using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Net.Http.Headers;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Pages;
using Typebeat.Web.Packages;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The maps of the game on /play. The installed game keeps every map's files on disk; in the browser
/// they stay here, and the game shows all of them as its own from the start, reading a map's files
/// when a player lands on it:
///
///  - GET /play/library                 → every playable set, with all the game lists, sorts and filters maps by
///  - GET /play/library/{setId}         → one set: the same, the names of its files and its charts' text
///  - GET /play/library/{setId}/{file}  → one of those files, addressed by its content: {sha256}.{extension}
///
/// <para>The list holds what the /play picker does (a published set of an unrestricted mapper, with a
/// package and a difficulty). A set and its files take the media gate of every other map route, so a
/// hidden set is its owner's alone and a removed one is nobody's. Only the CURRENT version's files are
/// served, so what a mapper took out of a map stays out.</para>
///
/// <para>Videos are never named, because the browser game plays none: the rule for which file is a
/// video is the audio-only download's (<see cref="AudioOnlyPackage"/>). They are not refused either;
/// the full download hands them to anyone.</para>
///
/// <para>A file's address changes with its bytes, but it is still only kept a day, as covers and
/// previews are: a takedown has to age out of the edge and of browsers (deploy/README.md).</para>
/// </summary>
public static class PlayLibraryEndpoints
{
    public const string Path = "/play/library";

    private const string file_cache_control = "public, max-age=86400";

    /// <summary>What a file without a usable extension is addressed with. The edge caches by extension.</summary>
    private const string other_extension = ".bin";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(Path, GetLibraryAsync).CacheOutput(CachePolicies.PlayLibrary);
        app.MapGet(Path + "/{setId:long}", GetSetAsync).CacheOutput(CachePolicies.PlayMap);
        // Not output-cached: range requests make a poor entry, as for the other media.
        app.MapGet(Path + "/{setId:long}/{file}", GetFileAsync);
    }

    private static async Task<IResult> GetLibraryAsync(HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        const string listed = $"s.status IN {BeatmapsetEndpoints.PublishedSql} AND NOT u.restricted AND {BeatmapsetCardSql.HasPackage} AND {BeatmapsetCardSql.HasPlayableDiff}";

        return answer(ctx, new { sets = await readSetsAsync(conn, listed) });
    }

    private static async Task<IResult> GetSetAsync(long setId, HttpContext ctx, Db db, IFileStore store)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await PlayEndpoints.CanSeeSetMediaAsync(ctx, conn, setId))
            return Results.NotFound();

        var set = (await readSetsAsync(conn, "s.id = @setId", setId)).SingleOrDefault();

        if (set is not { VersionId: { } versionId })
            return Results.NotFound();

        var manifest = await PackageAssembler.ReadManifestAsync(conn, versionId);
        var charts = new Dictionary<string, byte[]>();

        try
        {
            foreach (var file in manifest.Where(f => AudioOnlyPackage.IsDifficulty(f.Filename)))
            {
                await using var blob = await store.OpenBlobReadAsync(file.Sha256, ctx.RequestAborted);
                using var buffer = new MemoryStream();
                await blob.CopyToAsync(buffer, ctx.RequestAborted);
                charts.Add(file.Filename, buffer.ToArray());
            }
        }
        catch (FileNotFoundException)
        {
            return Results.NotFound();
        }

        var plan = AudioOnlyPackage.Plan(charts.Select(c => (c.Key, c.Value)));

        set.Files = manifest.Where(f => !plan.Omits(f.Filename)).Select(f =>
        {
            byte[]? chart = charts.GetValueOrDefault(f.Filename);
            string? text = chart is null ? null : exactText(chart);

            return new FileEntry
            {
                Name = f.Filename,
                File = Convert.ToHexStringLower(f.Sha256) + extensionOf(f.Filename),
                Size = f.Size,
                Text = text,
                Data = text is null ? chart : null,
            };
        }).ToList();

        return answer(ctx, set);
    }

    private static async Task<IResult> GetFileAsync(long setId, string file, HttpContext ctx, Db db, IFileStore store)
    {
        // A wrong length or a stray character is a wrong address, not an error.
        const int hash_length = 64;

        if (file.Length <= hash_length || file.AsSpan(0, hash_length).ContainsAnyExcept("0123456789abcdef"))
            return Results.NotFound();

        byte[] sha256 = Convert.FromHexString(file.AsSpan(0, hash_length));
        string extension = file[hash_length..];

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await PlayEndpoints.CanSeeSetMediaAsync(ctx, conn, setId))
            return Results.NotFound();

        var names = await conn.QueryAsync<string>(
            """
            SELECT vf.filename
            FROM set_versions sv
            JOIN version_files vf ON vf.version_id = sv.id
            WHERE sv.set_id = @setId
              AND sv.version_no = (SELECT MAX(version_no) FROM set_versions WHERE set_id = @setId)
              AND vf.sha256 = @sha256
            """,
            new { setId, sha256 });

        // The extension decides the content type, so it has to be one the set itself gives these bytes.
        if (!names.Any(n => extensionOf(n) == extension))
            return Results.NotFound();

        Stream content;

        try
        {
            content = await store.OpenBlobReadAsync(sha256, ctx.RequestAborted);
        }
        catch (FileNotFoundException)
        {
            return Results.NotFound();
        }

        // An unpublished set's already carries private, no-store from the gate.
        if (string.IsNullOrEmpty(ctx.Response.Headers.CacheControl))
            ctx.Response.Headers.CacheControl = file_cache_control;

        return Results.Stream(content, contentType(extension),
            entityTag: new EntityTagHeaderValue($"\"{file[..hash_length]}\""), enableRangeProcessing: true);
    }

    /// <summary>
    /// The sets <paramref name="condition"/> keeps (aliases <c>s</c>, the set, and <c>u</c>, its owner), each
    /// with its live difficulties, easiest first. A difficulty's length and pace are the figures the game
    /// works out from the chart itself, so a map reads the same before and after it is opened.
    /// </summary>
    private static async Task<List<SetEntry>> readSetsAsync(NpgsqlConnection conn, string condition, long setId = 0)
    {
        var sets = (await conn.QueryAsync<SetRow>(
            $"""
            SELECT s.id                            AS Id,
                   v.id                            AS VersionId,
                   v.version_no                    AS Version,
                   s.status                        AS Status,
                   s.title                         AS Title,
                   s.title_unicode                 AS TitleUnicode,
                   s.artist                        AS Artist,
                   s.artist_unicode                AS ArtistUnicode,
                   s.source                        AS Source,
                   s.tags                          AS Tags,
                   array_to_string(s.languages, ',') AS Languages,
                   s.owner_id                      AS CreatorId,
                   u.username::text                AS Creator,
                   s.submitted_at                  AS Submitted,
                   s.updated_at                    AS Updated,
                   s.bpm::double precision         AS Bpm,
                   '/' || s.cover_key              AS Cover
            FROM beatmapsets s
            JOIN users u ON u.id = s.owner_id
            LEFT JOIN set_versions v
                   ON v.set_id = s.id
                  AND v.version_no = (SELECT MAX(version_no) FROM set_versions WHERE set_id = s.id)
            WHERE {condition}
            ORDER BY s.id
            """,
            new { setId })).ToList();

        var difficulties = (await conn.QueryAsync<DifficultyRow>(
            $"""
            SELECT b.id                      AS Id,
                   b.set_id                  AS SetId,
                   b.version_name            AS Name,
                   b.filename                AS File,
                   b.checksum_md5            AS Md5,
                   b.difficulty_rating       AS Stars,
                   b.drain_length_s          AS Length,
                   b.target_wpm              AS TargetWpm,
                   b.wpm::double precision   AS Wpm,
                   b.freestyle_percentage    AS Freestyle
            FROM beatmaps b
            JOIN beatmapsets s ON s.id = b.set_id
            JOIN users u ON u.id = s.owner_id
            WHERE {condition} AND b.filename LIKE '%.osu'
            ORDER BY b.difficulty_rating, b.id
            """,
            new { setId })).ToLookup(d => d.SetId);

        return sets.Select(s => new SetEntry
        {
            VersionId = s.VersionId,
            Id = s.Id,
            Version = s.Version ?? 0,
            Status = BeatmapsetEndpoints.StatusString(s.Status),
            Title = s.Title,
            TitleUnicode = given(s.TitleUnicode),
            Artist = s.Artist,
            ArtistUnicode = given(s.ArtistUnicode),
            Source = given(s.Source),
            Tags = given(s.Tags),
            Languages = given(s.Languages),
            CreatorId = s.CreatorId,
            Creator = s.Creator,
            Submitted = s.Submitted,
            Updated = s.Updated,
            // No dedicated ranked-date column; updated_at is the anchor the lookup and the set route use.
            Ranked = s.Status is "ranked" or "loved" ? s.Updated : null,
            Bpm = s.Bpm,
            Cover = s.Cover,
            Difficulties = difficulties[s.Id].Select(d => new DifficultyEntry
            {
                Id = d.Id,
                Name = d.Name,
                File = d.File,
                Md5 = d.Md5,
                Stars = d.Stars,
                Length = d.Length,
                TargetWpm = d.TargetWpm,
                Wpm = d.Wpm,
                Freestyle = d.Freestyle is > 0 ? d.Freestyle : null,
            }).ToList(),
        }).ToList();

        static string? given(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>
    /// The payload as JSON with an entity tag over it, so that a browser that still has it is told so
    /// (by the output cache, from the second request on) instead of being sent it again.
    /// </summary>
    private static IResult answer(HttpContext ctx, object payload)
    {
        string json = JsonConvert.SerializeObject(payload, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

        ctx.Response.Headers.ETag = $"\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))}\"";
        return Results.Text(json, "application/json", Encoding.UTF8);
    }

    /// <summary>The chart as text, or null when its bytes would not come back exactly: they are its identity.</summary>
    private static string? exactText(byte[] chart)
    {
        string text = Encoding.UTF8.GetString(chart);
        return Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(chart) ? text : null;
    }

    private static string extensionOf(string filename)
    {
        string extension = System.IO.Path.GetExtension(filename).ToLowerInvariant();

        return extension.Length is > 1 and <= 9 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? extension : other_extension;
    }

    /// <summary>
    /// Only what the game plays, draws or types with is named for what it is. Everything else a package may
    /// hold (a video that is also the song included) goes out as plain bytes, which no browser opens as a page.
    /// </summary>
    private static string contentType(string extension) => extension switch
    {
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    // The wire shape. Empty fields are left out: the list holds every set.

    private sealed class SetEntry
    {
        [JsonIgnore]
        public long? VersionId { get; init; }

        [JsonProperty("id")]
        public required long Id { get; init; }

        [JsonProperty("version")]
        public required int Version { get; init; }

        [JsonProperty("status")]
        public required string Status { get; init; }

        [JsonProperty("title")]
        public required string Title { get; init; }

        [JsonProperty("titleUnicode")]
        public string? TitleUnicode { get; init; }

        [JsonProperty("artist")]
        public required string Artist { get; init; }

        [JsonProperty("artistUnicode")]
        public string? ArtistUnicode { get; init; }

        [JsonProperty("source")]
        public string? Source { get; init; }

        [JsonProperty("tags")]
        public string? Tags { get; init; }

        /// <summary>Canonical names, comma-separated, as the .osu line has them.</summary>
        [JsonProperty("languages")]
        public string? Languages { get; init; }

        [JsonProperty("creatorId")]
        public required long CreatorId { get; init; }

        [JsonProperty("creator")]
        public required string Creator { get; init; }

        [JsonProperty("submitted")]
        public required DateTime Submitted { get; init; }

        [JsonProperty("updated")]
        public required DateTime Updated { get; init; }

        [JsonProperty("ranked")]
        public DateTime? Ranked { get; init; }

        [JsonProperty("bpm")]
        public double? Bpm { get; init; }

        /// <summary>The covers' path without a size: the page adds /card.jpg and the like.</summary>
        [JsonProperty("cover")]
        public string? Cover { get; init; }

        [JsonProperty("difficulties")]
        public required List<DifficultyEntry> Difficulties { get; init; }

        /// <summary>Only in a single set's answer.</summary>
        [JsonProperty("files")]
        public List<FileEntry>? Files { get; set; }
    }

    private sealed class DifficultyEntry
    {
        [JsonProperty("id")]
        public required long Id { get; init; }

        [JsonProperty("name")]
        public required string Name { get; init; }

        /// <summary>The name of its chart among the set's files.</summary>
        [JsonProperty("file")]
        public required string File { get; init; }

        [JsonProperty("md5")]
        public required string Md5 { get; init; }

        [JsonProperty("stars")]
        public required double Stars { get; init; }

        /// <summary>Seconds from the first lyric line to the end of the last.</summary>
        [JsonProperty("length")]
        public required double Length { get; init; }

        [JsonProperty("targetWpm")]
        public double? TargetWpm { get; init; }

        [JsonProperty("wpm")]
        public double? Wpm { get; init; }

        [JsonProperty("freestyle")]
        public double? Freestyle { get; init; }
    }

    private sealed class FileEntry
    {
        /// <summary>The file's path in the map.</summary>
        [JsonProperty("name")]
        public required string Name { get; init; }

        /// <summary>What to ask the file route for.</summary>
        [JsonProperty("file")]
        public required string File { get; init; }

        [JsonProperty("size")]
        public required long Size { get; init; }

        /// <summary>A chart's content, which is this text in UTF-8.</summary>
        [JsonProperty("text")]
        public string? Text { get; init; }

        /// <summary>A chart's content in base64, when it is not valid UTF-8.</summary>
        [JsonProperty("data")]
        public byte[]? Data { get; init; }
    }

    // Dapper matches these by column ORDER; timestamptz arrives as a UTC DateTime.
    private sealed record SetRow(
        long Id, long? VersionId, int? Version, string Status, string Title, string TitleUnicode, string Artist, string ArtistUnicode,
        string Source, string Tags, string? Languages, long CreatorId, string Creator, DateTime Submitted, DateTime Updated, double? Bpm, string? Cover);

    private sealed record DifficultyRow(
        long Id, long SetId, string Name, string File, string Md5, double Stars, double Length, double? TargetWpm, double? Wpm, double? Freestyle);
}
