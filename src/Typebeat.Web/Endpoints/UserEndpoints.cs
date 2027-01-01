using System.Globalization;
using Dapper;
using Microsoft.Extensions.Primitives;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// GET /api/v2/users/{lookup}/{ruleset?}: the client's GetUserRequest, fired by the profile
/// overlay (UserProfileOverlay) whenever a user is shown, and by LocalUserStatisticsProvider for
/// the local player's own statistics. Without this route the request never completes and the
/// overlay spins forever. Returns the APIUser payload UserWire.User builds; the statistics block is
/// assembled by the shared <see cref="UserStatisticsWire"/> so the in-game profile, the login
/// payload, the website profile and /rankings all agree.
///
/// <para>The <c>?key=id|username</c> hint (GetUserRequest) disambiguates a numeric username from an
/// id; absent, an all-digit lookup is treated as an id. Restricted/deleted users 404 (the overlay
/// shows "user not found" rather than hanging).</para>
///
/// <para>
/// THE <c>{ruleset}</c> SEGMENT IS VALIDATED, and that is a fix rather than pedantry. This server
/// has exactly one ruleset, so the handler has nothing to do with the value; the route however is
/// two segments wide and therefore swallows every other two-segment <c>users/{id}/...</c> path the
/// client can construct. Task 81 found the consequence: <c>users/{id}/kudosu</c> and
/// <c>users/{id}/recent_activity</c> did not 404, they matched HERE and answered a user object,
/// which is worse than a 404 because the caller is expecting a list and gets a deserialisation
/// failure instead of a plain "no such route". Anything that is not this server's ruleset now 404s.
/// </para>
///
/// <para>
/// GET /api/v2/users/lookup?ids[]=..: the client's LookupUsersRequest, the batch read behind its
/// UserLookupCache (a replay's HUD team flag, chat and multiplayer user fills). Answers osu's
/// <c>{ "users": [...] }</c> (GetUsersResponse) with the compact user, for the ids that exist and are
/// visible, in no promised order (the cache matches by id). No statistics, as osu-web's
/// LookupController sends none either. Its one extra is copied: a top-level <c>global_rank</c>
/// (<c>{ rank, ruleset_id }</c>, the pp rank, null when unranked) when the request names a
/// <c>ruleset_id</c>, which the dashboard's currently-online list does so its Rank sort has a rank.
/// </para>
///
/// <para>
/// GET /api/v2/users?ids[]=..: the client's GetUsersRequest (target <c>users/?ids[]=</c>, whose
/// trailing slash routes here), the other batch form, answered by the same lookup under the same
/// rules. Its one caller is MultiplayerClient.PopulateUsers, which fills every room user's
/// <c>User</c> from it, and the client finds its own <c>LocalUser</c> through that field: a room whose
/// users stay unresolved cannot be created or joined at all (the client's post-join setup throws).
/// It is served since this server hosts the multiplayer hub. Like osu-web's UsersController.index
/// it also carries each user's <c>statistics_rulesets</c>, whose global rank the participant panel
/// prints beside the player's name (<see cref="UserWire.RulesetStatistics"/>): the profile's own
/// pp rank, read with the users themselves in one statement whatever the batch size.
/// </para>
/// </summary>
public static class UserEndpoints
{
    /// <summary>The most ids one lookup answers: the client's own cap (LookupUsersRequest) and osu's.</summary>
    public const int MaxLookupIds = 50;

    public static void Map(IEndpointRouteBuilder app)
    {
        // Anonymous since backlog 406: the payload reads no viewer and is the public profile page's
        // data, so a guest client's profile overlay can open it too.
        app.MapGet("/api/v2/users/{lookup}", Handle);
        app.MapGet("/api/v2/users/{lookup}/{ruleset}", HandleWithRuleset);

        // The literal segment outranks {lookup} above, so it also catches the client's trailing-slash
        // form (users/lookup/?ids[]=). Anonymous like the profile it is a subset of.
        app.MapGet("/api/v2/users/lookup", LookupAsync);

        // GetUsersRequest's users/?ids[]=, the trailing slash included (an empty {lookup} never binds).
        app.MapGet("/api/v2/users", UsersAsync);
    }

    /// <summary>
    /// The batch lookup. A request with no <c>ids[]</c> at all is not a lookup but a profile fetch of a
    /// user NAMED "lookup", which this literal route would otherwise shadow, so it is answered as one.
    /// </summary>
    private static async Task<IResult> LookupAsync(HttpContext ctx, Db db)
    {
        if (!ctx.Request.Query.TryGetValue("ids[]", out var raw))
            return await Handle("lookup", ctx, db);

        int? rulesetId = int.TryParse(ctx.Request.Query["ruleset_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? r : null;

        return await BatchAsync(raw, withRulesetStatistics: false, ctx, db, rulesetId);
    }

    /// <summary>
    /// GetUsersRequest's batch: the lookup's answer with each user's <c>statistics_rulesets</c>, and
    /// an empty list for no <c>ids[]</c>.
    /// </summary>
    private static Task<IResult> UsersAsync(HttpContext ctx, Db db)
        => BatchAsync(ctx.Request.Query["ids[]"], withRulesetStatistics: true, ctx, db);

    /// <summary>
    /// The one batch read both forms answer: at most <see cref="MaxLookupIds"/> distinct ids,
    /// restricted and deleted users simply absent, as <c>{ "users": [compact user] }</c>, each user
    /// carrying <see cref="UserWire.CompactWithRulesetStatistics"/>'s statistics when
    /// <paramref name="withRulesetStatistics"/> asks for them.
    /// </summary>
    private static async Task<IResult> BatchAsync(StringValues raw, bool withRulesetStatistics, HttpContext ctx, Db db, int? globalRankRulesetId = null)
    {
        long[] ids = raw
                     .Select(s => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : 0)
                     .Where(id => id > 0)
                     .Distinct()
                     .Take(MaxLookupIds)
                     .ToArray();

        var users = new List<object>();

        if (ids.Length > 0)
        {
            await using var conn = await db.OpenAsync(ctx.RequestAborted);

            var rows = await conn.QueryAsync<LookupRow>(new CommandDefinition(
                withRulesetStatistics || globalRankRulesetId != null ? batch_with_ranks_sql : batch_sql,
                new { ids }, cancellationToken: ctx.RequestAborted));

            string urlBase = $"{ctx.Request.Scheme}://{ctx.Request.Host.Value ?? string.Empty}";

            foreach (var r in rows)
            {
                var compact = UserWire.Compact(urlBase, r.Id, r.Username, r.CountryCode, r.AvatarKey);
                users.Add(withRulesetStatistics ? UserWire.CompactWithRulesetStatistics(compact, r.GlobalRank)
                    : globalRankRulesetId is int rulesetId ? UserWire.CompactWithGlobalRank(compact, r.GlobalRank, rulesetId)
                    : compact);
            }
        }

        return WireJson.Ok(new { users });
    }

    /// <summary>
    /// The batch's users: the ids that exist and are visible. Restricted and deleted users are
    /// invisible here as on the profile route: simply absent.
    /// </summary>
    private const string batch_sql =
        """
        SELECT u.id AS Id, u.username::text AS Username, u.country_code::text AS CountryCode, u.avatar_key AS AvatarKey
        FROM users u
        WHERE u.id = ANY(@ids) AND NOT u.restricted AND u.deleted_at IS NULL
        ORDER BY u.id
        """;

    /// <summary>
    /// <see cref="batch_sql"/> with each user's pp rank, in the SAME statement, so the batch is one
    /// round trip whatever its size. The rank is <see cref="PpRanking.RankedTotalsSql"/>'s, the one
    /// the profile serves, JOINED from outside, so its window still ranks every pp-earning player
    /// and a user is ranked on the whole board rather than among the batch. A user with no
    /// pp-earning play has no row there: a null rank, as the profile has it.
    /// </summary>
    private static readonly string batch_with_ranks_sql =
        $"""
         SELECT u.id AS Id, u.username::text AS Username, u.country_code::text AS CountryCode, u.avatar_key AS AvatarKey,
                r.global_rank AS GlobalRank
         FROM users u
         LEFT JOIN ({PpRanking.RankedTotalsSql}) r ON r.user_id = u.id
         WHERE u.id = ANY(@ids) AND NOT u.restricted AND u.deleted_at IS NULL
         ORDER BY u.id
         """;

    /// <summary>
    /// The two-segment form. <c>GetUserRequest</c> builds its target as
    /// <c>users/{lookup}/{ruleset?.ShortName}</c>, so the segment is either this server's ruleset
    /// or empty (which routes to the one-segment overload instead); anything else is not a profile
    /// fetch at all and must not be answered as one.
    /// </summary>
    private static Task<IResult> HandleWithRuleset(string lookup, string ruleset, HttpContext ctx, Db db)
        => string.Equals(ruleset, UserWire.PlayMode, StringComparison.OrdinalIgnoreCase)
            ? Handle(lookup, ctx, db)
            : Task.FromResult(WireJson.Error(StatusCodes.Status404NotFound, "not found"));

    private static async Task<IResult> Handle(string lookup, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        string key = ctx.Request.Query["key"].ToString();
        bool byId = key == "id" || (key.Length == 0 && long.TryParse(lookup, NumberStyles.None, CultureInfo.InvariantCulture, out _));

        // Restricted/deleted users are invisible everywhere else; the profile fetch is no exception.
        var row = byId && long.TryParse(lookup, NumberStyles.None, CultureInfo.InvariantCulture, out long id)
            ? await conn.QuerySingleOrDefaultAsync<UserRow>(user_select + " WHERE u.id = @id AND NOT u.restricted AND u.deleted_at IS NULL", new { id })
            : await conn.QuerySingleOrDefaultAsync<UserRow>(user_select + " WHERE u.username = @lookup::citext AND NOT u.restricted AND u.deleted_at IS NULL", new { lookup });

        if (row is null)
            return WireJson.Error(StatusCodes.Status404NotFound, "user not found");

        var ranking = await UserStatisticsWire.ForUserAsync(conn, row.Id, DateTimeOffset.UtcNow, ctx.RequestAborted);

        // The profile overlay's five subsection counters, from the same fragments the section
        // endpoints page over (ProfileScoreEndpoints). Landed WITH those endpoints, never before
        // them: a section whose list works and whose count does not is a wrong number on screen.
        var sections = await ProfileScores.CountsForUserAsync(conn, row.Id, ctx.RequestAborted);

        // The two graph subsections read their series off the user object rather than fetching.
        var playMonths = await PlayHistory.ForUserAsync(conn, row.Id, ct: ctx.RequestAborted);
        var viewMonths = await ReplayViews.ForUserAsync(conn, row.Id, ct: ctx.RequestAborted);

        // The Beatmaps section's headings, from the predicates its list endpoint pages over.
        var beatmapsets = await ProfileBeatmapsets.CountsForUserAsync(conn, row.Id, ctx.RequestAborted);

        // The header's two follow buttons. The viewer half of the follow state is not needed here.
        var follows = await Follows.ProfileStateAsync(conn, row.Id, viewerId: 0, ctx.RequestAborted);
        int mapperFollowers = await Follows.MapperFollowerCountAsync(conn, row.Id, ctx.RequestAborted);

        var profile = new UserWire.UserProfile(
            row.Id, row.Username, row.CountryCode, row.AvatarKey, row.CoverKey, row.IsAdmin, row.CreatedAt, row.LastVisit, ranking,
            sections,
            playMonths.Select(m => history(m.Month, m.Plays)).ToList(),
            viewMonths.Select(m => history(m.Month, m.Views)).ToList(),
            beatmapsets,
            (int)follows.Followers,
            mapperFollowers,
            await VersusRecord.OfAsync(conn, row.Id, ctx.RequestAborted),
            row.PmFriendsOnly);

        return WireJson.Ok(UserWire.User(profile, ctx.Request.Scheme, ctx.Request.Host.Value ?? string.Empty));
    }

    /// <summary>
    /// One point of a profile history graph. The client binds <c>start_date</c> to a plain
    /// <c>DateTime</c> and only ever reads its month, so the month's first day is sent with no time
    /// and no offset; an instant with a zone would invite a timezone shift across the boundary the
    /// rollups were deliberately bucketed in UTC to avoid (024_play_history.sql).
    /// </summary>
    private static UserHistoryCountWire history(DateOnly month, long count) => new()
    {
        StartDate = month.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Count = count,
    };

    // The play/score aggregates that used to be joined in here now come from
    // UserStatisticsWire.ForUserAsync, which reads user_stats itself so the login payload gets the
    // same numbers from the same place.
    private const string user_select =
        """
        SELECT u.id AS Id, u.username::text AS Username, u.country_code AS CountryCode,
               u.avatar_key AS AvatarKey, u.is_admin AS IsAdmin, u.created_at AS CreatedAt,
               u.last_visit AS LastVisit, u.cover_key AS CoverKey, u.pm_friends_only AS PmFriendsOnly
        FROM users u
        """;

    // created_at/last_visit are timestamptz; Npgsql materializes them as DateTime (Kind=Utc).
    // Positional: Dapper matches by column order, so new columns are appended.
    private sealed record UserRow(
        long Id, string Username, string CountryCode, string? AvatarKey, bool IsAdmin,
        DateTime CreatedAt, DateTime? LastVisit, string? CoverKey, bool PmFriendsOnly);

    private sealed class LookupRow
    {
        public long Id { get; set; }
        public string Username { get; set; } = string.Empty;
        public string CountryCode { get; set; } = "XX";
        public string? AvatarKey { get; set; }

        /// <summary>The pp rank, read only by <see cref="batch_with_ranks_sql"/>; null when unranked.</summary>
        public long? GlobalRank { get; set; }
    }
}
