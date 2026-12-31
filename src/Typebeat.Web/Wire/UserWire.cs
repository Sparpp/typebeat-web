using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Wire;

/// <summary>
/// Shared builder for the user JSON the client's APIUser/APIMe consume (Online/API/Requests/
/// Responses/APIUser.cs). MemberSerialization.OptIn: only [JsonProperty]-named fields are read,
/// and every one absent from the payload falls back to its C# default; so we emit only the
/// handful the login/profile paths actually dereference. <c>session_verification_method</c> is
/// sent only for an account whose email is not verified yet (see <see cref="Me"/>); its absence
/// leaves APIMe.SessionVerificationMethod null, which keeps APIAccess on the Online path instead of
/// RequiresSecondFactorAuth.
/// </summary>
public static class UserWire
{
    /// <summary>The single ruleset short name; matches the client's typebeat ruleset ShortName.</summary>
    public const string PlayMode = "typebeat";

    /// <summary>
    /// The APIMe payload for GET /api/v2/me/. <paramref name="scheme"/>/<paramref name="host"/>
    /// come from the incoming request so the avatar URL is served back from this same host.
    /// <paramref name="ranking"/>'s statistics block is the SAME <see cref="ProfileStatistics"/> object
    /// the profile fetch serves (built by <see cref="UserStatisticsWire.ForUserAsync"/>), not a zeroed
    /// stand-in: the login response lands in the client's <c>api.LocalUser</c> and is read straight
    /// back out by anything holding an APIUser for the local player, so a placeholder there is simply
    /// a wrong number waiting to be printed. Its rank history fields ride along for the same reason.
    /// <paramref name="sessionVerificationMethod"/>, when given, is added as
    /// <c>session_verification_method</c> (the client's APIMe enum value, "mail"), which holds the client
    /// on its code form; null leaves the payload exactly as it was.
    /// </summary>
    public static object Me(AuthedUser user, string scheme, string host, UserStatisticsWire.Ranking ranking, string? sessionVerificationMethod = null,
                            bool pmFriendsOnly = false)
    {
        object me = meFields(user, scheme, host, ranking, pmFriendsOnly);

        if (sessionVerificationMethod is null)
            return me;

        var withMethod = JObject.FromObject(me, JsonSerializer.Create(WireJson.Settings));
        withMethod["session_verification_method"] = sessionVerificationMethod;
        return withMethod;
    }

    private static object meFields(AuthedUser user, string scheme, string host, UserStatisticsWire.Ranking ranking, bool pmFriendsOnly) => new
    {
        id = user.Id,
        username = user.Username,
        country_code = user.CountryCode,
        avatar_url = AvatarUrl(scheme, host, user.AvatarKey),
        is_supporter = false,
        is_admin = user.IsAdmin,
        is_bot = false,
        is_active = true,
        // Private messages from followed players only (users.pm_friends_only), the setting the game
        // reads back from here and changes through PUT me/options.
        pm_friends_only = pmFriendsOnly,
        playmode = PlayMode,
        statistics = ranking.Statistics,
        // Backend only (backlog 520): the client stores both and draws neither yet.
        rank_history = ranking.RankHistory,
        rank_highest = ranking.RankHighest,
        // APIMe reads this (defaults to empty string); no score-processing pipeline in M1.
        score_processing_notice_url = "",
    };

    /// <summary>
    /// The APIUser payload for GET /api/v2/users/{lookup} (GetUserRequest): the profile overlay's
    /// fetch. A superset of <see cref="Me"/> with the header fields the profile page reads
    /// (join_date, cover, last_visit), real <see cref="ProfileStatistics"/>, and the profile
    /// SECTION data the overlay's subsections read straight off the user object.
    ///
    /// <para>
    /// THE SECTION COUNTS (<c>scores_*_count</c>, <c>beatmap_playcounts_count</c>) are not
    /// decoration and not optional. <c>PaginatedProfileSubsection.GetCount</c> reads them here to
    /// print the number beside each subsection heading, so an absent key defaults to 0 and a player
    /// with plenty gets a confident zero over a list of their own scores, which is the fabricated
    /// number tasks 74, 75 and 80 removed elsewhere. They are computed by
    /// <see cref="Scoring.ProfileScores.CountsForUserAsync"/> from the SAME fragments the section
    /// endpoints page over, so the heading and the rows under it always agree.
    /// </para>
    ///
    /// <para>
    /// THE HISTORY ARRAYS (<c>monthly_playcounts</c>, <c>replays_watched_counts</c>) feed the two
    /// graph subsections, which fetch nothing of their own. They hide themselves below two data
    /// points, so a new account gets no chart rather than a flat line of one bar.
    /// </para>
    ///
    /// <para>
    /// <c>profile_order</c> is deliberately NOT sent. The website stores a per-user section order,
    /// but over its own finer-grained vocabulary (<c>pinned</c>, <c>best-scores</c>, ...), which
    /// names nothing the client has (<c>top_ranks</c>, <c>historical</c>); forwarding it would land
    /// on the client's "no usable order was stated" fallback and change nothing.
    /// </para>
    /// </summary>
    public static object User(UserProfile p, string scheme, string host) => new
    {
        id = p.Id,
        username = p.Username,
        country_code = p.CountryCode,
        avatar_url = AvatarUrl(scheme, host, p.AvatarKey),
        // The uploaded profile banner (users.cover_key), or none. The client reads the cover object
        // over cover_url (its cover_url setter is overwritten by cover), so both carry it.
        cover_url = coverUrl(scheme, host, p.CoverKey) ?? "",
        cover = new { url = coverUrl(scheme, host, p.CoverKey), custom_url = coverUrl(scheme, host, p.CoverKey), id = (string?)null },
        is_supporter = false,
        is_admin = p.IsAdmin,
        is_bot = false,
        is_active = true,
        is_online = false,
        is_deleted = false,
        pm_friends_only = p.PmFriendsOnly,
        join_date = p.JoinedAt.ToString("o"),
        last_visit = p.LastVisit?.ToString("o"),
        playmode = PlayMode,
        // The profile header reads these list fields; absent → null default is a NRE risk in some
        // header components, so emit empty arrays defensively.
        badges = Array.Empty<object>(),
        groups = Array.Empty<object>(),
        statistics = p.Ranking.Statistics,
        // Scoring.RankHistory: the last 90 days in osu-web's shape and the best rank ever, both
        // null for a player never snapshotted. Backend only (backlog 520): nothing draws them yet.
        rank_history = p.Ranking.RankHistory,
        rank_highest = p.Ranking.RankHighest,

        // Null for a player who never played a match from the Versus queue.
        versus_stats = p.Versus is { } versus ? new { wins = versus.Wins, losses = versus.Losses } : null,

        // Profile sections. Counts first, then the two graph series.
        scores_pinned_count = p.Sections.Pinned,
        scores_best_count = p.Sections.Best,
        scores_first_count = p.Sections.FirstPlaces,
        scores_recent_count = p.Sections.Recent,
        beatmap_playcounts_count = p.Sections.MostPlayed,
        monthly_playcounts = p.MonthlyPlayCounts,
        replays_watched_counts = p.ReplaysWatchedCounts,

        // The Beatmaps section's headings (Scoring.ProfileBeatmapsets, the same predicates its list
        // endpoint pages over). nominated has no data here and stays absent (0).
        favourite_beatmapset_count = p.Beatmapsets.Favourite,
        ranked_beatmapset_count = p.Beatmapsets.Ranked,
        loved_beatmapset_count = p.Beatmapsets.Loved,
        pending_beatmapset_count = p.Beatmapsets.Pending,
        graveyard_beatmapset_count = p.Beatmapsets.Graveyard,
        guest_beatmapset_count = p.Beatmapsets.Guest,

        // user_follows: 'user' follows are the header's followers button, 'mapper' follows its
        // mapping subscribers button. Restricted followers are not counted, as on the website.
        follower_count = p.FollowerCount,
        mapping_follower_count = p.MappingFollowerCount,
    };

    private static string? coverUrl(string scheme, string host, string? coverKey)
        => coverKey is null ? null : $"{scheme}://{host}/{coverKey}";

    /// <summary>Everything the user endpoint needs to render a full profile payload.
    /// JoinedAt/LastVisit are UTC DateTimes (timestamptz); "o" formatting appends the Z the
    /// client parses as an offset.</summary>
    public sealed record UserProfile(
        long Id,
        string Username,
        string CountryCode,
        string? AvatarKey,
        string? CoverKey,
        bool IsAdmin,
        DateTime JoinedAt,
        DateTime? LastVisit,
        UserStatisticsWire.Ranking Ranking,
        Scoring.ProfileScores.SectionCounts Sections,
        IReadOnlyList<UserHistoryCountWire> MonthlyPlayCounts,
        IReadOnlyList<UserHistoryCountWire> ReplaysWatchedCounts,
        Scoring.ProfileBeatmapsets.BeatmapsetCounts Beatmapsets,
        int FollowerCount,
        int MappingFollowerCount,
        Scoring.VersusRecord? Versus,
        bool PmFriendsOnly = false);

    /// <summary>
    /// A populated UserStatistics (Users/UserStatistics.cs). grade_counts only carries ss/s/a (the
    /// client DTO has no b/c/d); hit_accuracy is a 0–100 percentage (the client divides by 100 for
    /// display).
    ///
    /// <para>
    /// <c>global_rank</c> IS THE pp RANK (<see cref="Scoring.PpRanking"/>), not the cumulative-score
    /// rank. The client has exactly one rank slot and every surface that reads it pairs it with pp:
    /// the profile header prints "Global Ranking" beside a "pp" value, the results screen's Overall
    /// Ranking panel puts the rank change next to the pp change, and the toolbar shows the two
    /// deltas side by side. Filling that slot with the score rank would make a play read "+37pp,
    /// rank unchanged" (or worse, moved for an unrelated reason). It also matches osu, where this
    /// field has always been the pp rank, and the website, which has led with pp since task 61. The
    /// cumulative-score metric is NOT lost from the client: its VALUE still ships as
    /// <c>ranked_score</c> (and the results screen has a row for it); only its rank has no slot,
    /// and that board lives on the website.
    /// </para>
    ///
    /// <para>
    /// <c>pp</c> is ALWAYS a number, 0 for a player with no pp-earning play, because a weighted sum
    /// over no plays genuinely is 0; it is not unknown. Null would be actively harmful here: the
    /// toolbar's delta display falls back to <c>Before.PP ?? After.PP</c>, so a null "before" would
    /// render a player's FIRST pp ever as a gain of nothing. <c>global_rank</c> stays null when
    /// unranked, which is the client's existing convention for "no rank" (a dash in
    /// GlobalRankDisplay, a hidden counter in the toolbar), and <c>is_ranked</c> tracks it so the
    /// payload cannot claim to be ranked and rankless at once.
    /// </para>
    /// </summary>
    public static object ProfileStatistics(
        double totalPp, long? ppRank, double? ppRankPercent, long? countryRank, long rankedScore, long totalScore, int playCount, long playTimeS,
        double accuracyPercent, int ss, int s, int a,
        long totalHits, int maximumCombo, long replaysWatched) => new
    {
        level = new { current = 1, progress = 0 },
        // 2dp, as osu serves it: the client rounds to whole pp for display, and pinning the wire to
        // a stable number keeps the login and profile payloads byte-identical for the same user.
        pp = Math.Round(totalPp, 2, MidpointRounding.AwayFromZero),
        global_rank = wireRank(ppRank),
        // The rank as a fraction of every pp-ranked player (0..1), which the profile header's tier colour reads.
        global_rank_percent = ppRankPercent,
        // The same pp board within the player's country (PpRanking.CountryRankForUserAsync); null
        // when unranked or the country is unknown, which the header shows as a dash.
        country_rank = wireRank(countryRank),
        ranked_score = rankedScore,
        hit_accuracy = accuracyPercent,
        play_count = playCount,
        play_time = (int?)playTimeS,
        total_score = totalScore,
        is_ranked = ppRank is not null,
        grade_counts = new { ss, s, a },
        // The profile header's extended details (UserStatisticsWire reads them).
        total_hits = totalHits,
        maximum_combo = maximumCombo,
        replays_watched_by_others = replaysWatched,
    };

    /// <summary>
    /// The compact user (id, username, country, absolute avatar_url) that rides inside another
    /// payload: a beatmapset's creator. The same shape as a leaderboard row's user.
    /// </summary>
    /// <param name="urlBase">This host's <c>{scheme}://{host}</c>, as the set payloads already carry it.</param>
    public static ScoreUserWire Compact(string urlBase, long id, string username, string countryCode, string? avatarKey) => new()
    {
        Id = id,
        Username = username,
        CountryCode = countryCode,
        AvatarUrl = avatarUrlOn(urlBase, avatarKey),
    };

    /// <summary>
    /// The user GET /api/v2/users?ids[]= answers (GetUsersRequest): <paramref name="compact"/>, as
    /// users/lookup sends it, plus osu's <c>statistics_rulesets</c>, keyed by ruleset short name and
    /// so here only ever by <see cref="PlayMode"/>. osu-web sends that key under each ruleset the
    /// player has statistics for; every player here has this ruleset's, so it is always present,
    /// unranked players included, as the profile always sends its statistics block.
    /// </summary>
    public static object CompactWithGlobalRank(ScoreUserWire compact, long? ppRank, int rulesetId) => new
    {
        id = compact.Id,
        username = compact.Username,
        country_code = compact.CountryCode,
        avatar_url = compact.AvatarUrl,
        global_rank = ppRank is long rank ? new { rank, ruleset_id = rulesetId } : null,
    };

    public static object CompactWithRulesetStatistics(ScoreUserWire compact, long? ppRank) => new
    {
        id = compact.Id,
        username = compact.Username,
        country_code = compact.CountryCode,
        avatar_url = compact.AvatarUrl,
        statistics_rulesets = new Dictionary<string, object> { [PlayMode] = RulesetStatistics(ppRank) },
    };

    /// <summary>
    /// One <c>statistics_rulesets</c> entry, read by the client into a <c>UserStatistics</c>.
    ///
    /// <para>
    /// ONLY <c>global_rank</c> and <c>is_ranked</c>, deliberately. The client's <c>UserStatistics</c>
    /// needs nothing to deserialize (no required member, its two structs default when absent, and its
    /// one converter sits inside <c>variants</c>, which is not sent), and its one reader of this copy
    /// is the multiplayer participant panel, which prints <c>GlobalRank</c> beside each player's name
    /// as "#1,234". Every other statistic a player has is the profile's to serve, and a partial copy
    /// of them here would only be numbers nothing reads. <c>is_ranked</c> rides along because the
    /// client's is a plain bool that reads an absent key as false: without it every ranked player's
    /// entry would claim a rank and no ranking at once, the contradiction
    /// <see cref="ProfileStatistics"/> already rules out (and osu-web always sends the key).
    /// </para>
    ///
    /// <para>
    /// Both are the PROFILE's (<see cref="ProfileStatistics"/>, the pp rank), through the same
    /// conversion: null and false for an unranked player exactly as the profile sends them.
    /// </para>
    /// </summary>
    public static object RulesetStatistics(long? ppRank) => new
    {
        global_rank = wireRank(ppRank),
        is_ranked = ppRank is not null,
    };

    /// <summary>A rank as the client's <c>int?</c> rank slots read it: null for no rank.</summary>
    private static int? wireRank(long? rank) => rank is { } r ? (int)r : null;

    /// <summary>
    /// Absolute avatar URL: the user's uploaded avatar (<paramref name="avatarKey"/>, a served
    /// store key) when set, else the self-hosted default served by StubEndpoints. Never null and
    /// always absolute; the client's APIUser falls back to a ppy CDN URL for a null/relative
    /// avatar_url, so every payload emits a full URL on THIS host.
    /// </summary>
    public static string AvatarUrl(string scheme, string host, string? avatarKey = null)
        => avatarUrlOn($"{scheme}://{host}", avatarKey);

    private static string avatarUrlOn(string urlBase, string? avatarKey)
        => avatarKey is null
            ? $"{urlBase}/img/default-avatar.png"
            : $"{urlBase}/{avatarKey}";
}
