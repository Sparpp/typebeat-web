using Dapper;
using Microsoft.AspNetCore.Antiforgery;
using Typebeat.Web.Data;
using Typebeat.Web.Pages.Beatmapsets;

namespace Typebeat.Web.Pages.Play;

/// <summary>
/// /play boots the WebAssembly client when staged. The classic fallback (?classic=1)
/// lists PUBLISHED maps that have a playable .osu
/// difficulty and an assembled package, rendered with the shared beatmapset card (in "play mode",
/// the download rail becomes a play button). Its gameplay is a JS reimplementation
/// (typebeat-core.js). Either way the page mints the antiforgery request token its cookie-authed
/// fetches send: /play/session for the client (session.js), /play/token and /play/submit for the
/// classic player (play.js).
///
/// <para>Published, not ranked-only, since backlog 230: a pending or unranked set is world-readable
/// everywhere else on the site and /play/submit already stores its plays <c>ranked = false</c>, so
/// there was nothing left for the picker to protect. The card's own status pill is what tells the
/// visitor which kind of map they are about to play.</para>
///
/// <para><c>/play?set={id}</c> is the deep link the shared beatmapset card's webplay rail points at:
/// the picker still renders, but the named set is handed to play.js as <c>autoPlay</c> so it loads
/// straight onto the difficulty step (or, for a one-difficulty set, the start gate). An id that is
/// missing, unpublished or not playable is simply ignored (the visitor lands on the picker), never
/// an error page. <c>&amp;diff={beatmapId}</c> additionally preselects one difficulty of that set,
/// on the set page's own terms: honoured when it belongs to the set and is live, ignored otherwise.</para>
/// </summary>
public sealed class IndexModel(Db db, IAntiforgery antiforgery, IWebHostEnvironment hosting) : TypebeatPageModel
{
    /// <summary>
    /// Only sets satisfying this are playable: exactly what the /play/map endpoints need. The
    /// status list is <see cref="Typebeat.Web.Endpoints.BeatmapsetEndpoints.PublishedSql"/>,
    /// and it must stay equal to <see cref="BeatmapsetCardModel.CanWebplay"/>, or the picker and the
    /// rail on every other listing would disagree about what is playable.
    /// </summary>
    private const string playable_filter =
        $"s.status IN {Endpoints.BeatmapsetEndpoints.PublishedSql} AND {BeatmapsetCardSql.HasPackage} AND {BeatmapsetCardSql.HasPlayableDiff}";

    /// <summary>
    /// The listing's and the landing page's visibility rule: restricted mappers' sets are delisted site-wide
    /// (their profiles 404), so they are neither offered nor opened by a deep link; the owner
    /// still finds their own.
    /// </summary>
    private const string visible_filter = "(NOT u.restricted OR s.owner_id = @viewerId)";

    public IReadOnlyList<BeatmapsetCardModel> Maps { get; private set; } = [];
    public string CsrfToken { get; private set; } = string.Empty;

    /// <summary>The card named by <c>?set={id}</c>, or null when there is nothing to auto-open.</summary>
    public BeatmapsetCardModel? AutoPlay { get; private set; }

    /// <summary>The difficulty named by <c>&amp;diff={beatmapId}</c> when it is a live difficulty of
    /// <see cref="AutoPlay"/>, else 0 (the player then shows its difficulty step as usual).</summary>
    public long AutoPlayDiffId { get; private set; }

    public bool UseBrowserClient { get; private set; }

    public async Task OnGetAsync(long set = 0, long diff = 0)
    {
        CsrfToken = antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? string.Empty;

        if (set > 0)
            await shareAsync(set, diff);

        // The game loads its library through the API; only the classic picker needs SQL card data.
        UseBrowserClient = Request.Query["classic"] != "1" && hosting.WebRootFileProvider.GetFileInfo("client/main.js").Exists;
        if (UseBrowserClient)
            return;

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        long viewerId = CurrentUser?.Id ?? 0;

        // Reuse the canonical card SQL, then keep only published sets that are actually playable in
        // the browser: a live .osu difficulty (for /play/map/{id}/osu) and an assembled package.
        Maps = (await conn.QueryAsync<BeatmapsetCardModel>(
            BeatmapsetCardSql.Page(BeatmapsetCardSql.Select, $"WHERE {visible_filter} AND {playable_filter}",
                "ORDER BY s.play_count DESC, s.id DESC", limit: 60),
            new { viewerId })).ToList();

        if (set <= 0)
            return;

        // Resolved separately rather than searched in Maps: the picker is capped at 60, so a
        // long-tail set's deep link must still open.
        AutoPlay = await conn.QuerySingleOrDefaultAsync<BeatmapsetCardModel>(
            $"""
            {BeatmapsetCardSql.Select}
            WHERE s.id = @set AND {visible_filter} AND {playable_filter}
            """,
            new { viewerId, set });

        if (AutoPlay is null || diff <= 0)
            return;

        // Same membership + liveness predicate the media routes and /play/token resolve a named
        // difficulty through, so a deep link can never preselect something they would refuse.
        AutoPlayDiffId = await conn.ExecuteScalarAsync<long>(
            """
            SELECT COALESCE((
                SELECT b.id FROM beatmaps b
                WHERE b.id = @diff AND b.set_id = @set
                  AND b.filename IS NOT NULL AND b.filename LIKE '%.osu'
            ), 0)
            """,
            new { set, diff });
    }

    /// <summary>A shared link to a map's play is shown as the map's own page is (<see cref="SetModel.PreviewOf"/>), as long as that page is public.</summary>
    private async Task shareAsync(long setId, long diffId)
    {
        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        if (await SetQueries.DetailsAsync(conn, setId, viewerId: 0) is not { OwnerRestricted: false } set || !Endpoints.BeatmapsetEndpoints.IsPublished(set.Status))
            return;

        var diffs = await SetQueries.DiffsAsync(conn, setId);
        var named = diffs.FirstOrDefault(d => d.Id == diffId);
        var preview = SetModel.PreviewOf(set, named ?? diffs.FirstOrDefault(), named is not null);

        ViewData["ShareTitle"] = $"{preview.Title} · type!beat";
        ViewData["ShareDescription"] = preview.Description;
        ViewData["OgImage"] = preview.Image;
        ViewData["ShareUrl"] = $"{Seo.CANONICAL_ORIGIN}/play?set={setId}" + (named is null ? string.Empty : $"&diff={named.Id}");
    }
}
