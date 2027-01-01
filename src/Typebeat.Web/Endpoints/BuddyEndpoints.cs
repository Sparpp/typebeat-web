using System.Globalization;
using Dapper;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Scoring;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The score feed consumed by the Discord bot ("Buddy", discord-buddybot).
///
/// This is deliberately NOT part of the osu-compatible /api/v2 wire surface that the game client
/// speaks: it is a private integration feed, shaped for a poller. It is guarded by a single static
/// key (<c>TYPEBEAT_BUDDY_KEY</c>) rather than OAuth, because the consumer is a service, not a
/// user, and issuing it a user token would give it far more authority than reading recent plays.
/// When the key is unset the endpoint 404s, so a deploy that has not opted in exposes nothing.
///
/// The contract is cursor-based: the caller passes the highest score id it has already handled and
/// gets the next batch in ascending id order. That makes the poller idempotent and restart-safe
/// without any server-side per-consumer state, and it can never silently skip a score the way a
/// timestamp window can when clocks or long transactions misbehave.
///
/// Rows are enriched with the two facts a notification needs but a client cannot cheaply derive:
/// the play's CURRENT position on its map's leaderboard, and whether it is the player's own best.
/// Deriving those here keeps the leaderboard rules (best-per-user, and which board a set's status
/// selects) in one place instead of reimplemented in the bot.
///
/// Every body here and on the ops routes that share the key goes through <see cref="WireJson"/>
/// (S1-029), like the wire routes: one serializer, explicit property names, and the
/// <c>{"error": "..."}</c> envelope for a failure that has a message. The key gate's own 404 and 401
/// stay bodyless.
/// </summary>
public static class BuddyEndpoints
{
    /// <summary>Header carrying the shared key. Chosen over Authorization so it cannot be confused with a bearer token.</summary>
    public const string KEY_HEADER = "X-Buddy-Key";

    private const int default_limit = 50;
    private const int max_limit = 200;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/scores/recent", RecentAsync);
        app.MapGet("/api/v2/beatmapsets/newly-ranked", NewlyRankedAsync);
        app.MapGet("/api/v2/reports/recent", ReportsAsync);
    }

    /// <summary>
    /// Maps reported since the caller's cursor (<c>reports.id</c>), newest last. The bot
    /// sends each to the operator alone: a row says who reported whom, so it never goes to a channel.
    ///
    /// <para>Chat messages the game reported (<see cref="ReportEndpoints"/>) are in the same rows, cursored
    /// over the same id, for a caller that asks for them with <c>include=messages</c>: a row of
    /// <c>kind</c> <c>message</c> carries the message (its id, channel and the channel's type, sender and text), the reason the game
    /// sent and the reporter's own words, and no set. Without it they are passed over, so a caller that
    /// reads map reports alone is served exactly what it was.</para>
    /// </summary>
    private static async Task<IResult> ReportsAsync(HttpContext ctx, Db db, IConfiguration config)
    {
        if (!Authorised(ctx, config, out IResult? failure))
            return failure!;

        long afterId = 0;
        if (long.TryParse(ctx.Request.Query["after_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedAfter))
            afterId = Math.Max(0, parsedAfter);

        int limit = default_limit;
        if (int.TryParse(ctx.Request.Query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit))
            limit = Math.Clamp(parsedLimit, 1, max_limit);

        bool messages = ctx.Request.Query["include"].ToString().Split(',').Contains("messages");

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var list = (await conn.QueryAsync<ReportRow>(
            $"""
            SELECT r.id              AS Id,
                   'beatmapset'      AS Kind,
                   bs.id             AS SetId,
                   {MetadataDisplay.RomanizedSql("bs", "artist")} AS Artist,
                   {MetadataDisplay.RomanizedSql("bs", "title")} AS Title,
                   owner.username::text    AS Creator,
                   reporter.username::text AS Reporter,
                   r.reason          AS Reason,
                   NULL::bigint      AS MessageId,
                   NULL::text        AS Channel,
                   NULL::text        AS Sender,
                   NULL::text        AS Content,
                   NULL::text        AS Comments,
                   NULL::text        AS ChannelType
            FROM reports r
            JOIN beatmapsets bs      ON bs.id = r.set_id
            JOIN users owner         ON owner.id = bs.owner_id
            LEFT JOIN users reporter ON reporter.id = r.reporter_id
            WHERE r.id > @afterId
            UNION ALL
            SELECT r.id, 'message', NULL, NULL, NULL, NULL, reporter.username::text, r.reason,
                   m.id, c.name, COALESCE(sender.username::text, m.discord_name), m.content, r.comments, c.type
            FROM reports r
            JOIN chat_messages m     ON m.id = r.message_id
            JOIN chat_channels c     ON c.id = m.channel_id
            LEFT JOIN users sender   ON sender.id = m.user_id
            LEFT JOIN users reporter ON reporter.id = r.reporter_id
            WHERE r.id > @afterId AND @messages
            ORDER BY 1
            LIMIT @limit
            """,
            new { afterId, limit, messages })).ToList();

        return WireJson.Ok(new
        {
            cursor = list.Count > 0 ? list[^1].Id : afterId,
            count = list.Count,
            reports = list,
        });
    }

    /// <summary>
    /// Sets that were RANKED since the caller's cursor, newest last.
    ///
    /// <para>Cursored over <c>moderation_actions.id</c> rather than any column on the set itself.
    /// That is deliberate: <c>beatmapsets</c> only has the FIRST time a set was ranked, and <c>updated_at</c>
    /// is bumped by any edit, so it cannot distinguish "was ranked" from "the mapper fixed a typo".
    /// The audit row is the only monotonic record of the transition, which also makes this feed
    /// idempotent under re-ranking: unrank-then-rank writes a second row and is announced again,
    /// which is correct, while a set edited after ranking is not.</para>
    ///
    /// <para>The set's CURRENT status is re-checked at read time, so a set ranked and then
    /// unranked before the bot polled is never announced.</para>
    /// </summary>
    private static async Task<IResult> NewlyRankedAsync(HttpContext ctx, Db db, IConfiguration config)
    {
        if (!Authorised(ctx, config, out IResult? failure))
            return failure!;

        long afterId = 0;
        if (long.TryParse(ctx.Request.Query["after_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedAfter))
            afterId = Math.Max(0, parsedAfter);

        int limit = default_limit;
        if (int.TryParse(ctx.Request.Query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit))
            limit = Math.Clamp(parsedLimit, 1, max_limit);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var rows = await conn.QueryAsync<RankedSetRow>(
            $"""
            SELECT ma.id                                        AS EventId,
                   bs.id                                        AS SetId,
                   {MetadataDisplay.RomanizedSql("bs", "artist")} AS Artist,
                   {MetadataDisplay.RomanizedSql("bs", "title")} AS Title,
                   bs.language                                  AS Language,
                   array_to_string(bs.languages, ',')           AS LanguagesStored,
                   bs.explicit                                  AS Explicit,
                   bs.cover_key                                 AS CoverKey,
                   owner.username                               AS Creator,
                   actor.username                               AS RankedBy,
                   ma.created_at                                AS RankedAt,
                   -- a difficulty the set no longer has, or never got, keeps a row without a filename
                   (SELECT count(*) FROM beatmaps b WHERE b.set_id = bs.id AND b.filename IS NOT NULL)          AS DifficultyCount,
                   (SELECT min(b.difficulty_rating) FROM beatmaps b WHERE b.set_id = bs.id AND b.filename IS NOT NULL) AS MinStars,
                   (SELECT max(b.difficulty_rating) FROM beatmaps b WHERE b.set_id = bs.id AND b.filename IS NOT NULL) AS MaxStars,
                   (SELECT max(b.drain_length_s) FROM beatmaps b WHERE b.set_id = bs.id AND b.filename IS NOT NULL)    AS LengthSeconds
            FROM moderation_actions ma
            JOIN beatmapsets bs ON bs.id = ma.set_id
            JOIN users owner    ON owner.id = bs.owner_id
            JOIN users actor    ON actor.id = ma.actor_id
            WHERE ma.id > @afterId
              AND ma.action = 'rank'
              -- still ranked now: a rank later reverted must not be announced
              AND bs.status = 'ranked'
            ORDER BY ma.id
            LIMIT @limit
            """,
            new { afterId, limit });

        var list = rows.ToList();

        await AttachReviewContributorsAsync(conn, list, ctx.RequestAborted);

        return WireJson.Ok(new
        {
            cursor = list.Count > 0 ? list[^1].EventId : afterId,
            count = list.Count,
            sets = list,
        });
    }

    /// <summary>
    /// Fills each ranked set's <see cref="RankedSetRow.ReviewContributors"/>, in ONE query for the whole batch: the
    /// players who are not beatmap nominators and had map review flags on the set (068) that its owner answered, so
    /// staff can notice people whose reviews help maps rank.
    ///
    /// <para>A flag counts when its owner marked it fixed or won't fix, on any round of the set; a withdrawn flag, an
    /// open one and a flag of a deleted review never do. A contributor is judged NOW: not a map reviewer, not an
    /// admin, not somebody who worked on the set (<see cref="Collaborators.InvolvedSql"/>), and not restricted or
    /// deleted (the site-wide delisting convention, so staff are never pointed at an account they could not promote).</para>
    ///
    /// <para><see cref="ReviewContributorRow.PreviousRankedContributions"/> counts the OTHER sets with at least one of
    /// the contributor's answered flags that were ranked by an earlier rank event than this one, read from the same
    /// audit rows and the same "still ranked" check as the feed itself.</para>
    /// </summary>
    public static async Task AttachReviewContributorsAsync(NpgsqlConnection conn, IReadOnlyList<RankedSetRow> sets, CancellationToken ct = default)
    {
        if (sets.Count == 0)
            return;

        long[] eventIds = sets.Select(s => s.EventId).ToArray();
        long[] setIds = sets.Select(s => s.SetId).ToArray();

        var contributors = await conn.QueryAsync<ReviewContributorRow>(new CommandDefinition(
            $"""
            WITH ev AS (
                SELECT e.event_id, e.set_id
                FROM unnest(@eventIds, @setIds) AS e(event_id, set_id)
            ),
            candidates AS (
                SELECT DISTINCT r.reviewer_id
                FROM map_reviews r
                WHERE r.set_id = ANY(@setIds) AND r.deleted_at IS NULL
            ),
            answered AS (
                SELECT r.set_id,
                       r.reviewer_id,
                       count(*) FILTER (WHERE f.status = '{MapReviews.StatusFixed}')::int   AS fixed,
                       count(*) FILTER (WHERE f.status = '{MapReviews.StatusWontFix}')::int AS wont_fix
                FROM map_reviews r
                JOIN map_review_flags f ON f.review_id = r.id
                WHERE r.reviewer_id IN (SELECT reviewer_id FROM candidates)
                  AND r.deleted_at IS NULL
                  AND f.withdrawn_at IS NULL
                  AND f.status IN ('{MapReviews.StatusFixed}', '{MapReviews.StatusWontFix}')
                GROUP BY r.set_id, r.reviewer_id
            )
            SELECT ev.event_id      AS EventId,
                   u.id             AS UserId,
                   u.username::text AS Username,
                   a.fixed          AS Fixed,
                   a.wont_fix       AS WontFix,
                   (SELECT count(*)::int
                      FROM answered o
                     WHERE o.reviewer_id = a.reviewer_id
                       AND o.set_id <> ev.set_id
                       AND EXISTS (SELECT 1
                                     FROM moderation_actions pm
                                     JOIN beatmapsets ps ON ps.id = pm.set_id
                                    WHERE pm.set_id = o.set_id
                                      AND pm.action = 'rank'
                                      AND pm.id < ev.event_id
                                      AND ps.status = 'ranked'
                                      AND NOT {Collaborators.InvolvedSql("o.reviewer_id", "ps.id")})) AS PreviousRankedContributions
            FROM ev
            JOIN answered a ON a.set_id = ev.set_id
            JOIN users u    ON u.id = a.reviewer_id
            WHERE NOT {Collaborators.InvolvedSql("u.id", "ev.set_id")}
              AND NOT u.map_reviewer
              AND NOT u.is_admin
              AND NOT u.restricted
              AND u.deleted_at IS NULL
            ORDER BY ev.event_id, (a.fixed + a.wont_fix) DESC, u.id
            """,
            new { eventIds, setIds }, cancellationToken: ct));

        var byEvent = contributors.ToLookup(c => c.EventId);

        foreach (var set in sets)
            set.ReviewContributors = byEvent[set.EventId].ToList();
    }

    /// <summary>
    /// Shared key check for every endpoint here, and for the operational readouts in
    /// <see cref="OpsEndpoints"/>, which are gated by the same key and the same consumer. Returns
    /// false with the response to send. Public so there is exactly ONE implementation of the gate
    /// (and of the constant-time comparison under it) rather than a copy per endpoint module.
    /// </summary>
    public static bool Authorised(HttpContext ctx, IConfiguration config, out IResult? failure)
    {
        string? expected = config["TYPEBEAT_BUDDY_KEY"];

        if (string.IsNullOrWhiteSpace(expected))
        {
            failure = Results.NotFound();
            return false;
        }

        string? provided = ctx.Request.Headers[KEY_HEADER];

        if (string.IsNullOrEmpty(provided) || !CryptographicEquals(provided, expected))
        {
            failure = Results.Unauthorized();
            return false;
        }

        failure = null;
        return true;
    }

    /// <summary>Mapped by NAME, as with <see cref="RecentScoreRow"/>.</summary>
    public sealed class ReportRow
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        /// <summary><c>beatmapset</c>, or <c>message</c> for a chat message (asked for with <c>include=messages</c>).</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; } = "beatmapset";

        /// <summary>The reported set; null on a chat message's row.</summary>
        [JsonProperty("setId")]
        public long? SetId { get; set; }

        [JsonProperty("artist")]
        public string? Artist { get; set; }

        [JsonProperty("title")]
        public string? Title { get; set; }

        [JsonProperty("creator")]
        public string? Creator { get; set; }

        /// <summary>Null for a report sent signed out.</summary>
        [JsonProperty("reporter")]
        public string? Reporter { get; set; }

        [JsonProperty("reason")]
        public string? Reason { get; set; }

        /// <summary>The reported chat message, its channel's name, its sender and its text; on a chat message's row only.</summary>
        [JsonProperty("messageId", NullValueHandling = NullValueHandling.Ignore)]
        public long? MessageId { get; set; }

        [JsonProperty("channel", NullValueHandling = NullValueHandling.Ignore)]
        public string? Channel { get; set; }

        [JsonProperty("sender", NullValueHandling = NullValueHandling.Ignore)]
        public string? Sender { get; set; }

        [JsonProperty("content", NullValueHandling = NullValueHandling.Ignore)]
        public string? Content { get; set; }

        /// <summary>The reporter's own words, beside the reason the game sent.</summary>
        [JsonProperty("comments", NullValueHandling = NullValueHandling.Ignore)]
        public string? Comments { get; set; }

        /// <summary>The reported message's channel type (<c>chat_channels.type</c>: <c>PUBLIC</c>, <c>PM</c> or <c>MULTIPLAYER</c>); on a chat message's row only.</summary>
        [JsonProperty("channelType", NullValueHandling = NullValueHandling.Ignore)]
        public string? ChannelType { get; set; }
    }

    /// <summary>Mapped by NAME, as with <see cref="RecentScoreRow"/>.</summary>
    public sealed class RankedSetRow
    {
        /// <summary>The audit row's id: the cursor, NOT the set id (a set can be ranked twice).</summary>
        [JsonProperty("eventId")]
        public long EventId { get; set; }

        [JsonProperty("setId")]
        public long SetId { get; set; }

        [JsonProperty("artist")]
        public string? Artist { get; set; }

        [JsonProperty("title")]
        public string? Title { get; set; }

        /// <summary>The set's primary language (<c>beatmapsets.language</c>), as the bot has always read it.</summary>
        [JsonProperty("language")]
        public string? Language { get; set; }

        /// <summary>
        /// Every language the set declares, in the mapper's order (backlog 472). Sent BESIDE
        /// <see cref="Language"/>, never instead of it, so a bot that only knows the single field keeps
        /// working; empty when the set declares none.
        /// </summary>
        [JsonProperty("languages")]
        public string[] Languages => BeatmapLanguages.FromStoredList(LanguagesStored);

        /// <summary>
        /// <c>beatmapsets.languages</c> joined with commas: the text[] column is read through
        /// <c>array_to_string</c> as on every other route, and <see cref="Languages"/> splits it back.
        /// Ignored by both serializers so the bot never sees the joined form.
        /// </summary>
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string? LanguagesStored { get; set; }

        [JsonProperty("explicit")]
        public bool Explicit { get; set; }

        [JsonProperty("coverKey")]
        public string? CoverKey { get; set; }

        [JsonProperty("creator")]
        public string? Creator { get; set; }

        [JsonProperty("rankedBy")]
        public string? RankedBy { get; set; }

        [JsonProperty("rankedAt")]
        public DateTimeOffset RankedAt { get; set; }

        [JsonProperty("difficultyCount")]
        public int DifficultyCount { get; set; }

        [JsonProperty("minStars")]
        public double? MinStars { get; set; }

        [JsonProperty("maxStars")]
        public double? MaxStars { get; set; }

        [JsonProperty("lengthSeconds")]
        public double? LengthSeconds { get; set; }

        /// <summary>
        /// The players who are not beatmap nominators and whose review flags on this set its owner answered
        /// (<see cref="AttachReviewContributorsAsync"/>); empty when there are none. Not a column: filled by a second
        /// query over the whole batch.
        /// </summary>
        [JsonProperty("reviewContributors")]
        public List<ReviewContributorRow> ReviewContributors { get; set; } = [];
    }

    /// <summary>One entry of <see cref="RankedSetRow.ReviewContributors"/>. Mapped by NAME, as with <see cref="RecentScoreRow"/>.</summary>
    public sealed class ReviewContributorRow
    {
        /// <summary>The rank event this entry belongs to; groups the batch query's rows and never reaches the bot.</summary>
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public long EventId { get; set; }

        [JsonProperty("userId")]
        public long UserId { get; set; }

        [JsonProperty("username")]
        public string Username { get; set; } = string.Empty;

        /// <summary>The contributor's flags on this set, across every round, that the owner marked fixed or won't fix.</summary>
        [JsonProperty("answered")]
        public int Answered => Fixed + WontFix;

        [JsonProperty("fixed")]
        public int Fixed { get; set; }

        [JsonProperty("wontFix")]
        public int WontFix { get; set; }

        /// <summary>Other sets, ranked before this rank event and still ranked, with at least one of their answered flags.</summary>
        [JsonProperty("previousRankedContributions")]
        public int PreviousRankedContributions { get; set; }
    }

    private static async Task<IResult> RecentAsync(HttpContext ctx, Db db, IConfiguration config)
    {
        // Not configured = feature off, and the check 404s rather than 401s so an un-opted-in
        // deployment does not even advertise that the endpoint exists.
        if (!Authorised(ctx, config, out IResult? failure))
            return failure!;

        long afterId = 0;
        if (long.TryParse(ctx.Request.Query["after_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedAfter))
            afterId = Math.Max(0, parsedAfter);

        int limit = default_limit;
        if (int.TryParse(ctx.Request.Query["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit))
            limit = Math.Clamp(parsedLimit, 1, max_limit);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        // Only PASSED plays on a published set, and only rows that sit on their set's applicable
        // board: a ranked or loved set's board is its ranked rows, a pending/unranked set's board is
        // its unranked rows (every play on such a set is stored unranked by construction). A loved
        // play's pp is 0 (loved earns none), which the bot already reads as "nothing to show". This
        // mirrors ScoreEndpoints.Leaderboard so a position reported here matches the site exactly.
        // Hidden sets are excluded outright, and so are WIP ones: a WIP map serves no board
        // (BeatmapLeaderboard.BoardFor), so there is no position to announce.
        var rows = await conn.QueryAsync<RecentScoreRow>(
            $"""
            SELECT s.id                                             AS Id,
                   s.user_id                                        AS UserId,
                   u.username                                       AS Username,
                   u.avatar_key                                     AS AvatarKey,
                   s.beatmap_id                                     AS BeatmapId,
                   bs.id                                            AS SetId,
                   {MetadataDisplay.RomanizedSql("bs", "artist")} AS Artist,
                   {MetadataDisplay.RomanizedSql("bs", "title")} AS Title,
                   b.version_name                                   AS VersionName,
                   bs.status                                        AS SetStatus,
                   b.difficulty_rating                              AS StarRating,
                   s.total_score                                    AS TotalScore,
                   -- Performance points for this play (task 61). 0 means either a genuinely
                   -- worthless play or one not yet recomputed at the current formula version, so
                   -- the bot treats 0 as "nothing to show" rather than "zero pp earned". A held
                   -- play (Scoring/HeldScores.cs) is priced but has earned nothing yet.
                   CASE WHEN s.discord_held THEN 0 ELSE s.pp END    AS Pp,
                   s.rank                                           AS Rank,
                   s.accuracy                                       AS Accuracy,
                   s.max_combo                                      AS MaxCombo,
                   -- The map's cell count: one MaxResult per cell in maximum_statistics. That key
                   -- was 'great' until backlog 133 raised the cell judgement's MaxResult to
                   -- Perfect, so both are read and summed. A row only ever carries one of them, so
                   -- the sum is the count under either era's key and no row is double counted.
                   -- A hold's tail is stored as one of them too; its ticks take combo as well and
                   -- have a key of their own, so the sum is the map's full combo. For Japanese typed as
                   -- romaji or kana it is the number of keys instead.
                   COALESCE((s.maximum_statistics->>'perfect')::int, 0)
                     + COALESCE((s.maximum_statistics->>'great')::int, 0)
                     + COALESCE((s.maximum_statistics->>'large_tick_hit')::int, 0) AS Notes,
                   -- Misses as the site shows them (JudgementDisplay.MissColumn): dropped cells plus
                   -- cells left holding a wrong character, which are stored under 'good'.
                   GREATEST(COALESCE((s.statistics->>'miss')::int, 0), 0)
                     + GREATEST(COALESCE((s.statistics->>'good')::int, 0), 0) AS MissCount,
                   s.mods::text                                     AS ModsJson,
                   s.ranked                                         AS Ranked,
                   s.ended_at                                       AS EndedAt,
                   (s.replay_key IS NOT NULL)                       AS HasReplay,
                   -- Current position on the map's board: one plus the number of OTHER players
                   -- with a play on that board above this one, the earlier play winning a tie as
                   -- on the board. A restricted player is on no board
                   -- (BeatmapLeaderboard.PlayerListed), so is not counted ahead of anyone.
                   (SELECT count(DISTINCT o.user_id) + 1
                      FROM scores o
                      JOIN beatmaps ob  ON ob.id = o.beatmap_id
                      JOIN beatmapsets obs ON obs.id = ob.set_id
                     WHERE o.beatmap_id = s.beatmap_id
                       AND o.passed
                       AND o.ranked = (obs.status IN ('ranked', 'loved'))
                       AND o.user_id <> s.user_id
                       AND {BeatmapLeaderboard.PlayerListed("o")}
                       AND {BeatmapLeaderboard.OutranksRow("o", "s")}) AS Position,
                   -- Is this the play the board shows for the player? Distinguishes a genuine
                   -- improvement from a lesser replay that still happens to sit high, and from a
                   -- repeat that only equals the player's earlier best.
                   NOT EXISTS (SELECT 1
                                 FROM scores m
                                WHERE m.beatmap_id = s.beatmap_id
                                  AND m.user_id = s.user_id
                                  AND m.passed
                                  AND m.ranked = s.ranked
                                  AND {BeatmapLeaderboard.OutranksRow("m", "s")}) AS IsPersonalBest
            FROM scores s
            JOIN users u        ON u.id = s.user_id
            JOIN beatmaps b     ON b.id = s.beatmap_id
            JOIN beatmapsets bs ON bs.id = b.set_id
            WHERE s.id > @afterId
              AND s.passed
              AND bs.status IN ('ranked', 'pending', 'unranked', 'loved')
              AND s.ranked = (bs.status IN ('ranked', 'loved'))
              -- A difficulty taken out of its set has no board either.
              AND {BeatmapLeaderboard.Live("b")}
              -- Never announce a restricted or deleted account's play.
              AND NOT u.restricted
              AND u.deleted_at IS NULL
            ORDER BY s.id
            LIMIT @limit
            """,
            new { afterId, limit });

        var list = rows.ToList();

        return WireJson.Ok(new
        {
            // Echoed so the poller can advance its cursor without re-scanning the payload, and so
            // an empty batch still tells it where it stands.
            cursor = list.Count > 0 ? list[^1].Id : afterId,
            count = list.Count,
            scores = list,
        });
    }

    /// <summary>
    /// Length-independent, content-constant-time comparison, so the key cannot be recovered by
    /// timing the response.
    /// </summary>
    private static bool CryptographicEquals(string a, string b)
    {
        byte[] left = System.Text.Encoding.UTF8.GetBytes(a);
        byte[] right = System.Text.Encoding.UTF8.GetBytes(b);

        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Security.Cryptography.SHA256.HashData(left),
            System.Security.Cryptography.SHA256.HashData(right));
    }

    /// <summary>
    /// Mapped by NAME (not a positional record) on purpose: the SELECT above is long and will be
    /// edited, and positional mapping breaks silently when a column moves. Serialized through
    /// <see cref="WireJson"/> under the explicit camelCase names below, which are the names the bot
    /// has always read (System.Text.Json's web casing, before S1-029).
    /// </summary>
    public sealed class RecentScoreRow
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        [JsonProperty("userId")]
        public long UserId { get; set; }

        [JsonProperty("username")]
        public string Username { get; set; } = string.Empty;

        /// <summary>Storage key (avatars/{id}/{v}.jpg); the bot composes the absolute URL from its site base.</summary>
        [JsonProperty("avatarKey")]
        public string? AvatarKey { get; set; }

        [JsonProperty("beatmapId")]
        public long BeatmapId { get; set; }

        [JsonProperty("setId")]
        public long SetId { get; set; }

        [JsonProperty("artist")]
        public string? Artist { get; set; }

        [JsonProperty("title")]
        public string? Title { get; set; }

        [JsonProperty("versionName")]
        public string? VersionName { get; set; }

        [JsonProperty("setStatus")]
        public string SetStatus { get; set; } = string.Empty;

        [JsonProperty("starRating")]
        public double StarRating { get; set; }

        [JsonProperty("totalScore")]
        public long TotalScore { get; set; }

        [JsonProperty("pp")]
        public double Pp { get; set; }

        [JsonProperty("rank")]
        public string? Rank { get; set; }

        [JsonProperty("accuracy")]
        public double Accuracy { get; set; }

        [JsonProperty("maxCombo")]
        public int MaxCombo { get; set; }

        [JsonProperty("notes")]
        public int Notes { get; set; }

        [JsonProperty("missCount")]
        public int MissCount { get; set; }

        [JsonProperty("modsJson")]
        public string? ModsJson { get; set; }

        [JsonProperty("ranked")]
        public bool Ranked { get; set; }

        [JsonProperty("endedAt")]
        public DateTimeOffset EndedAt { get; set; }

        [JsonProperty("hasReplay")]
        public bool HasReplay { get; set; }

        [JsonProperty("position")]
        public int Position { get; set; }

        [JsonProperty("isPersonalBest")]
        public bool IsPersonalBest { get; set; }
    }
}
