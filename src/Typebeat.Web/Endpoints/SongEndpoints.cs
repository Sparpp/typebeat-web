using System.Globalization;
using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Newtonsoft.Json;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Songs;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// <c>POST /bss/songs</c>: the songs a map may be of, for the song choice in the editor's submission wizard. Answers with
/// the best guesses for the map in the body (<see cref="SongFinder.OfferAsync"/>), or with what fits its <c>query</c>.
/// The mapper's pick then goes into <c>PUT /bss/beatmapsets</c> as <c>song</c>. The wizard submits without a pick when
/// this fails, so a refusal here is a bare status that nobody is shown.
/// </summary>
public static class SongEndpoints
{
    /// <summary>Per user. The wizard asks once, and again at each pause while the mapper types a search.</summary>
    public static readonly FixedWindowLimiter Limiter = new(300, TimeSpan.FromMinutes(5));

    /// <summary>Several times the longest lyrics.</summary>
    private const long max_body_bytes = 256 * 1024;

    public static void Map(IEndpointRouteBuilder app)
        => app.MapPost("/bss/songs", FindAsync).RequireBearer();

    private static async Task<IResult> FindAsync(HttpContext ctx, Db db, SongFinder finder)
    {
        if (!Limiter.Allow(ctx.AuthedUser().Id.ToString(CultureInfo.InvariantCulture)))
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);

        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = max_body_bytes;

        BssSongsRequest? request;

        try
        {
            using var reader = new StreamReader(ctx.Request.Body);
            request = JsonConvert.DeserializeObject<BssSongsRequest>(await reader.ReadToEndAsync(ctx.RequestAborted));
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null)
            return Results.StatusCode(StatusCodes.Status422UnprocessableEntity);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);
        var set = await conn.QuerySingleOrDefaultAsync<(long? Id, string? Status)>(new CommandDefinition(
            "SELECT id, status FROM beatmapsets WHERE id = @BeatmapsetId AND owner_id = @userId",
            new { request.BeatmapsetId, userId = ctx.AuthedUser().Id }, cancellationToken: ctx.RequestAborted));

        var offers = string.IsNullOrWhiteSpace(request.Query)
            ? await finder.OfferAsync(conn, new SongQuery(request.Title, request.TitleUnicode, request.Artist, request.ArtistUnicode, phrasesOf(request), set.Id), ctx.RequestAborted)
            : new SongOffers(await finder.SearchAsync(conn, request.Query, set.Id, ctx.RequestAborted), null);

        // A ranked map's song is only a reviewer's to change (BssEndpoints), so there is nothing to choose.
        if (set.Status == "ranked")
            offers = offers with { Songs = offers.Songs.Where(s => s.Key == offers.Current).ToList() };

        return WireJson.Ok(new BssSongsResponse
        {
            Songs = offers.Songs.Select(s => new BssSongWire { Key = s.Key, Title = s.Title, Artist = s.Artist, Maps = s.Maps }).ToList(),
            Selected = offers.Current,
        });
    }

    /// <summary>The map's phrases as an upload of it would store them: its words with the marks only the game reads taken out.</summary>
    private static long[] phrasesOf(BssSongsRequest request)
        => SongText.Phrases([
            .. (request.Lyrics ?? []).Select(text => string.Join('\n', (text ?? "").Split('\n').Select(line => Typeability.Normalize(line)))),
            .. request.LyricsOriginal ?? [],
        ]);
}
