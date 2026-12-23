using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Search;

namespace Typebeat.Web.Pages.Beatmapsets;

/// <summary>
/// Public beatmap listing (/beatmapsets): free-text search through <see cref="FreeTextSearch"/>
/// (exact lexeme, prefix, substring and typo layers), a status filter row, three sorts, and
/// keyset "show more" paging: 50 per page, cursor on (sort key, id) carried in plain querystring
/// links so the page needs no JavaScript. With free text on the default sort the match tier leads
/// the order (and the cursor, as <c>after_tier</c>); an explicit sort keeps its own order.
///
/// <para>Output-cached for anonymous visitors for 30 s (backlog 366): the query keys the cache
/// varies by are the handler's own bindings below, so a new binding must be added to the
/// "listing" policy in Caching/CachePolicies.cs or two queries would share one page.</para>
/// </summary>
[OutputCache(PolicyName = CachePolicies.Listing)]
public sealed class ListingModel(Db db) : TypebeatPageModel
{
    public const int PageSize = 50;

    // The cursor's unix-microsecond range that still converts to a DateTime (ticks are 10 per microsecond).
    private static readonly long min_cursor_micros = (DateTime.MinValue.Ticks - DateTime.UnixEpoch.Ticks) / 10;
    private static readonly long max_cursor_micros = (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    public string Query { get; private set; } = string.Empty;
    public string Sort { get; private set; } = "newest";
    public string StatusFilter { get; private set; } = "any";

    /// <summary>When set (and the viewer is signed in), hides sets the viewer already has a score on.</summary>
    public bool Unplayed { get; private set; }

    /// <summary>Whether the "Unplayed" filter is offered (only meaningful for a signed-in viewer).</summary>
    public bool CanFilterUnplayed => CurrentUser is not null;

    public IReadOnlyList<BeatmapsetCardModel> Sets { get; private set; } = [];

    /// <summary>
    /// How many sets the whole search matches under every filter (all pages, not this one), shown
    /// above the cards as "1,234 results".
    /// </summary>
    public int TotalCount { get; private set; }

    /// <summary>"0 results", "1 result", "1,234 results", the same wording as the game's listing overlay.</summary>
    public static string FormatResultCount(int count)
        => $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? "result" : "results")}";

    /// <summary>Querystring link for the next page, or null when this page is the last.</summary>
    public string? NextPageUrl { get; private set; }

    private bool playMode;

    public async Task<IActionResult> OnGetAsync(string? q, string? s, string? status, bool? unplayed,
        long? after, [FromQuery(Name = "after_id")] long? afterId,
        [FromQuery(Name = "after_tier")] int? afterTier, string? mode = null)
    {
        playMode = mode == "play";
        Query = (q ?? string.Empty).Trim();
        Sort = s is "plays" or "favs" ? s : "newest";
        StatusFilter = status is "ranked" or "pending" or "wip" or "unranked" or "loved" ? status : "any";
        Unplayed = unplayed == true && CurrentUser is not null;

        // Any = every publicly browsable status ('pending', 'wip', 'unranked', 'ranked' and 'loved'
        // all are; hidden and removed never list). The Ranked/Pending/WIP/Unranked/Loved pills each
        // narrow to exactly their own status: the site labels every status separately, so its
        // Pending pill is not the game overlay's combined "Pending & WIP" category (s=pending on
        // the API), which the two pills side by side already cover.
        string statusPredicate = StatusFilter switch
        {
            "ranked" => "s.status = 'ranked'",
            "pending" => "s.status = 'pending'",
            "wip" => "s.status = 'wip'",
            "unranked" => "s.status = 'unranked'",
            "loved" => "s.status = 'loved'",
            _ => $"s.status IN {Endpoints.BeatmapsetEndpoints.PublishedSql}",
        };

        // Restricted mappers' sets are delisted site-wide (their profiles 404, so every
        // "mapped by" link would be dead); the owner still finds their own.
        var where = new StringBuilder($"WHERE {statusPredicate} AND (NOT u.restricted OR s.owner_id = @viewerId)");
        if (playMode)
            where.Append($" AND {BeatmapsetCardSql.HasPackage} AND {BeatmapsetCardSql.HasPlayableDiff}");
        var param = new Dapper.DynamicParameters();
        param.Add("viewerId", CurrentUser?.Id ?? 0);

        // Pull osu-web-style key:value operators (title:, star:>4, date:2026, …) out of the box;
        // whatever's left is the free text the site has always matched on. Unknown keys and
        // malformed operator values stay in the free text, so the query never errors.
        var search = BeatmapSearchQuery.Parse(Query);
        string freeText = search.FreeText;

        // Exact lexeme, prefix and substring layers, plus the typo fallback: one shared builder
        // (FreeTextSearch). Its predicate joins the WHERE once the fallback is decided, below.
        var textMatch = FreeTextSearch.Build(freeText);
        if (textMatch is not null)
        {
            foreach (var (name, value) in textMatch.Parameters)
                param.Add(name, value);
        }

        // Typed operators translate to strictly-parameterised WHERE clauses (columns come from the
        // parser whitelist only). Composes with the free-text predicate above and the sort/paging
        // cursor below.
        var (opSql, opParams) = BeatmapSearchSql.Build(search);
        if (opSql.Length > 0)
        {
            where.Append(opSql);
            foreach (var (name, value) in opParams)
                param.Add(name, value);
        }

        // "Unplayed" = the signed-in viewer has no score on any beatmap in the set. Gated on
        // Unplayed already being false when signed out, so @viewerId is always a real user here.
        if (Unplayed)
        {
            where.Append(
                "\nAND NOT EXISTS (SELECT 1 FROM scores sc JOIN beatmaps b ON b.id = sc.beatmap_id"
                + " WHERE b.set_id = s.id AND sc.user_id = @viewerId)");
        }

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        // The typo layer answers only a search nothing matches literally under every other filter
        // (status, operators, unplayed), and then it replaces the literal predicate outright. The
        // probe carries no cursor, so every page of one search takes the same branch.
        string? tier = textMatch?.TierSql;
        if (textMatch is not null)
        {
            string textWhere = textMatch.Where;

            if (textMatch.TypoWhere is not null
                && !await conn.ExecuteScalarAsync<bool>(
                    $"SELECT EXISTS (SELECT 1 FROM beatmapsets s JOIN users u ON u.id = s.owner_id\n{where}\nAND {textMatch.Where})",
                    param))
            {
                textWhere = textMatch.TypoWhere;
                tier = null; // one tier only: plain newest-first, and no after_tier in the cursor
            }

            where.Append("\nAND ").Append(textWhere);
        }

        // The result count, taken here: the WHERE now holds every filter and the settled text
        // predicate (literal or typo), but not yet the paging cursor, so it counts the whole search
        // and reads the same on every "show more" page. Same FROM and WHERE as the cards below (the
        // card SELECT only adds a LEFT JOIN, which neither drops nor repeats a set), so the count
        // cannot disagree with what the pages list.
        TotalCount = await conn.ExecuteScalarAsync<int>(
            $"SELECT count(*) FROM beatmapsets s JOIN users u ON u.id = s.owner_id\n{where}",
            param);

        string orderBy;
        string? cursor = null;

        // A timestamp cursor outside the DateTime range is ignored (the first page), not a 500.
        DateTime? afterTime = after is long micros && micros >= min_cursor_micros && micros <= max_cursor_micros
            ? DateTime.UnixEpoch.AddTicks(micros * 10)
            : null;

        // Match tier ranks only the default sort: "most played" and "most favourited" are the
        // visitor asking for that order, so they keep it exactly as before.

        switch (Sort)
        {
            case "plays":
                orderBy = "ORDER BY s.play_count DESC, s.id DESC";
                if (after is not null && afterId is not null)
                {
                    cursor = "AND (s.play_count, s.id) < (@afterNum, @afterId)";
                    param.Add("afterNum", (int)Math.Clamp(after.Value, int.MinValue, int.MaxValue));
                }
                break;

            case "favs":
                orderBy = "ORDER BY s.favourite_count DESC, s.id DESC";
                if (after is not null && afterId is not null)
                {
                    cursor = "AND (s.favourite_count, s.id) < (@afterNum, @afterId)";
                    param.Add("afterNum", (int)Math.Clamp(after.Value, int.MinValue, int.MaxValue));
                }
                break;

            case "newest" when tier is not null:
                // Free text on the default sort: best match tier first, newest within a tier. The
                // cursor leads with the tier (ascending) ahead of the (submitted_at, id) pair
                // (descending), so it cannot be one row comparison.
                orderBy = $"ORDER BY {tier}, s.submitted_at DESC, s.id DESC";
                if (afterTime is not null && afterId is not null)
                {
                    cursor = $"AND ({tier} > @afterTier OR ({tier} = @afterTier AND (s.submitted_at, s.id) < (@afterTs, @afterId)))";
                    param.Add("afterTs", afterTime.Value);
                    param.Add("afterTier", Math.Clamp(afterTier ?? FreeTextSearch.TierExact, FreeTextSearch.TierExact, FreeTextSearch.TierSubstring));
                }
                break;

            default:
                orderBy = "ORDER BY s.submitted_at DESC, s.id DESC";
                if (afterTime is not null && afterId is not null)
                {
                    // Cursor carries unix MICROseconds; timestamptz is microsecond-precise, so
                    // millisecond truncation could skip rows sharing the boundary instant.
                    cursor = "AND (s.submitted_at, s.id) < (@afterTs, @afterId)";
                    param.Add("afterTs", afterTime.Value);
                }
                break;
        }

        if (cursor is not null)
        {
            where.Append('\n').Append(cursor);
            param.Add("afterId", afterId!.Value);
        }

        // One extra row tells us whether a next page exists.
        var rows = (await conn.QueryAsync<BeatmapsetCardModel>(
            BeatmapsetCardSql.Page(playMode ? BeatmapsetCardSql.SelectForPlay : BeatmapsetCardSql.Select,
                where.ToString(), orderBy, PageSize + 1),
            param)).ToList();

        bool hasMore = rows.Count > PageSize;
        if (hasMore)
            rows.RemoveAt(PageSize);

        Sets = rows;

        if (hasMore)
        {
            var last = rows[^1];
            long nextAfter = Sort switch
            {
                "plays" => last.PlayCount,
                "favs" => last.FavouriteCount,
                _ => (last.Date.Ticks - DateTime.UnixEpoch.Ticks) / 10,
            };
            int? nextTier = null;
            if (tier is not null && Sort == "newest")
            {
                param.Add("lastId", last.Id);
                nextTier = await conn.ExecuteScalarAsync<int>(
                    $"SELECT {tier} FROM beatmapsets s JOIN users u ON u.id = s.owner_id WHERE s.id = @lastId",
                    param);
            }

            NextPageUrl = BuildUrl(nextAfter, last.Id, afterTier: nextTier);
        }

        if (!playMode)
            return Page();

        bool original = CurrentUser?.PreferOriginalMetadata ?? false;
        return new JsonResult(new
        {
            total = TotalCount,
            next = NextPageUrl,
            songs = Sets.Select(set => new
            {
                id = set.Id,
                title = set.DisplayTitle(original),
                artist = set.DisplayArtist(original),
                creator = set.Creator,
                creatorId = set.OwnerId,
                submitted = set.Date,
                cover = set.CoverUrl,
                explicitContent = set.Explicit,
                status = set.StatusLabel,
                difficulties = set.Diffs.Select(d => new
                {
                    id = d.Id,
                    name = d.Name,
                    lengthSeconds = d.LengthSeconds,
                    bpm = d.Bpm,
                    stars = BeatmapsetCardModel.FormatStars(d.Stars),
                    wpm = d.Wpm is double w ? BeatmapsetCardModel.FormatWpm(w) : null,
                    colour = DifficultyColour.ForStars(d.Stars),
                }),
            }),
        });
    }

    /// <summary>Listing URL preserving query/status/sort; cursor params only when paging.</summary>
    public string BuildUrl(long? after = null, long? afterId = null, string? sort = null, string? status = null, bool? unplayed = null,
        int? afterTier = null)
    {
        var parts = new List<string>();
        if (playMode)
            parts.Add("mode=play");

        if (Query.Length > 0)
            parts.Add("q=" + Uri.EscapeDataString(Query));

        string effectiveStatus = status ?? StatusFilter;
        if (effectiveStatus != "any")
            parts.Add("status=" + effectiveStatus);

        string effectiveSort = sort ?? Sort;
        if (effectiveSort != "newest")
            parts.Add("s=" + effectiveSort);

        if (unplayed ?? Unplayed)
            parts.Add("unplayed=true");

        if (after is not null && afterId is not null)
        {
            parts.Add($"after={after}");
            parts.Add($"after_id={afterId}");
            if (afterTier is not null)
                parts.Add($"after_tier={afterTier}");
        }

        return parts.Count == 0 ? "/beatmapsets" : "/beatmapsets?" + string.Join("&", parts);
    }

}
