using Dapper;
using Newtonsoft.Json;
using Npgsql;

namespace Typebeat.Web.Social;

/// <summary>
/// The map review change log (backlog 585, 074_map_review_changes.sql): one row for every change to a review, so the
/// Discord bot can keep a living post of each review in the map's forum thread. <see cref="RecordAsync"/> is called by
/// every review write in Endpoints/MapReviewEndpoints.cs, and the database records a restriction of a review's author
/// itself (094_restricted_reviews.sql); the reads here serve the bot's routes in Endpoints/BuddyReviewEndpoints.cs.
///
/// <para>
/// A change row carries no content. The feed answers with each named review's state as it is NOW, so a bot that reads
/// several changes to one review renders it once, and a review deleted since is reported deleted whatever the earlier
/// rows said.
/// </para>
/// </summary>
public static class MapReviewChanges
{
    /// <summary>A submission: the review's first batch, or flags added to it.</summary>
    public const string ActionSubmit = "submit";

    /// <summary>The reviewer changed a sent flag in place (backlog 584).</summary>
    public const string ActionEdit = "edit";

    public const string ActionWithdraw = "withdraw";

    /// <summary>
    /// The owner's answer to a flag: fixed, won't fix, or open again. Recorded when it is given, and again by the upload
    /// that announces it, which is when <see cref="StatesAsync"/> starts to say so.
    /// </summary>
    public const string ActionResolve = "resolve";

    /// <summary>The owner hid the review from their tray.</summary>
    public const string ActionHide = "hide";

    /// <summary>The owner showed a hidden review in their tray again.</summary>
    public const string ActionShow = "show";

    /// <summary>Its author or a moderator deleted the review, or its author was restricted.</summary>
    public const string ActionDelete = "delete";

    /// <summary>
    /// Records a change to <paramref name="reviewId"/>. Call it as the LAST statement of the transaction that makes the
    /// change, just before its commit: it takes the log's advisory lock, held to that commit, so a writer allocates its
    /// id only after the one before it has committed or rolled back and ids become visible in order (071's rule). It is
    /// always the last lock a review write takes. Only an upload, which records the answers it announces, waits on
    /// another lock while holding it: the beatmap change feed's, which is the last lock of everything that takes it.
    /// </summary>
    public static async Task RecordAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long reviewId, string action, CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('map-review-changes', 0))", transaction: tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO map_review_changes (review_id, action) VALUES (@reviewId, @action)",
            new { reviewId, action }, transaction: tx, cancellationToken: ct));
    }

    /// <summary>The highest change id there is, 0 when there is none: where a consumer starting now begins.</summary>
    public static Task<long> LatestIdAsync(NpgsqlConnection conn, CancellationToken ct)
        => conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COALESCE(max(id), 0) FROM map_review_changes", cancellationToken: ct));

    /// <summary>The changes after <paramref name="afterId"/>, oldest first, at most <paramref name="limit"/>.</summary>
    public static async Task<List<ChangeRow>> ChangesAsync(NpgsqlConnection conn, long afterId, int limit, CancellationToken ct)
        => (await conn.QueryAsync<ChangeRow>(new CommandDefinition(
            """
            SELECT c.id AS Id, c.review_id AS ReviewId, r.set_id AS SetId, c.action AS Action, c.changed_at AS ChangedAt
            FROM map_review_changes c
            JOIN map_reviews r ON r.id = c.review_id
            WHERE c.id > @afterId
            ORDER BY c.id
            LIMIT @limit
            """,
            new { afterId, limit }, cancellationToken: ct))).ToList();

    /// <summary>
    /// The ids of the set's reviews of its current round that are listed (not deleted, author not restricted), oldest
    /// first: what the bot posts when a thread for the set first appears.
    /// </summary>
    public static async Task<long[]> CurrentReviewIdsAsync(NpgsqlConnection conn, long setId, CancellationToken ct)
        => (await conn.QueryAsync<long>(new CommandDefinition(
            $"""
             SELECT r.id
             FROM map_reviews r
             JOIN users u ON u.id = r.reviewer_id
             WHERE r.set_id = @setId AND r.deleted_at IS NULL AND NOT u.restricted
               AND r.version_no = {MapReviews.RoundSql("@setId")}
             ORDER BY r.id
             """,
            new { setId }, cancellationToken: ct))).ToArray();

    /// <summary>
    /// Each review's current state, in the order of <paramref name="reviewIds"/>, with every flag it ever had (withdrawn
    /// ones marked, so the bot drops them) and the owner's answers as they were last announced
    /// (<see cref="MapReviews.AnnouncedStatusSql"/>). A review whose row is gone is left out.
    /// </summary>
    public static async Task<List<ReviewState>> StatesAsync(NpgsqlConnection conn, long[] reviewIds, CancellationToken ct)
    {
        if (reviewIds.Length == 0)
            return [];

        var reviews = (await conn.QueryAsync<ReviewState>(new CommandDefinition(
            $"""
             SELECT r.id AS Id, r.set_id AS SetId, r.reviewer_id AS ReviewerId, u.username::text AS Reviewer,
                    r.version_no AS VersionNo,
                    {MapReviews.RoundSql("r.set_id")} AS Round,
                    (r.deleted_at IS NOT NULL OR u.restricted) AS Deleted,
                    r.hidden_at IS NOT NULL AS Hidden,
                    (SELECT min(c.id) FROM map_review_changes c WHERE c.review_id = r.id) AS FirstChangeId
             FROM map_reviews r
             JOIN users u ON u.id = r.reviewer_id
             WHERE r.id = ANY(@reviewIds)
             """,
            new { reviewIds }, cancellationToken: ct))).ToDictionary(r => r.Id);

        var flags = (await conn.QueryAsync<FlagState>(new CommandDefinition(
            $"""
            SELECT f.id AS Id, f.review_id AS ReviewId, f.beatmap_id AS BeatmapId, b.version_name AS Difficulty,
                   b.difficulty_rating AS DifficultyRating, f.kind AS Kind, f.severity AS Severity, f.scope AS Scope,
                   f.part AS Part, f.line_index AS LineIndex, f.line_count AS LineCount, f.unit_index AS UnitIndex,
                   f.boundary_index AS BoundaryIndex, f.word_text AS WordText, f.anchor_ms AS AnchorMs,
                   f.word_start_ms AS WordStartMs, f.word_end_ms AS WordEndMs, f.target_ms AS TargetMs,
                   f.target_count AS TargetCount, f.target_split AS TargetSplit, f.detail_text AS Text,
                   {MapReviews.AnnouncedStatusSql} AS Status, f.announced_note AS ResolutionNote,
                   f.withdrawn_at IS NOT NULL AS Withdrawn,
                   f.setting_screen AS SettingScreen, f.setting_key AS SettingKey, f.setting_label AS SettingLabel,
                   f.batch AS Batch
            FROM map_review_flags f
            LEFT JOIN beatmaps b ON b.id = f.beatmap_id
            WHERE f.review_id = ANY(@reviewIds)
            ORDER BY f.review_id, f.id
            """,
            new { reviewIds }, cancellationToken: ct))).ToLookup(f => f.ReviewId);

        var states = new List<ReviewState>(reviewIds.Length);

        foreach (long id in reviewIds.Distinct())
        {
            if (!reviews.TryGetValue(id, out var review))
                continue;

            review.Flags = flags[id].ToList();
            states.Add(review);
        }

        return states;
    }

    /// <summary>One change, as the feed sends it. Mapped by NAME.</summary>
    public sealed class ChangeRow
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        [JsonProperty("reviewId")]
        public long ReviewId { get; set; }

        [JsonProperty("setId")]
        public long SetId { get; set; }

        /// <summary>One of the <c>Action*</c> constants.</summary>
        [JsonProperty("action")]
        public string Action { get; set; } = string.Empty;

        [JsonProperty("changedAt")]
        public DateTimeOffset ChangedAt { get; set; }
    }

    /// <summary>A review as it stands now. Mapped by NAME.</summary>
    public sealed class ReviewState
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        [JsonProperty("setId")]
        public long SetId { get; set; }

        [JsonProperty("reviewerId")]
        public long ReviewerId { get; set; }

        [JsonProperty("reviewer")]
        public string Reviewer { get; set; } = string.Empty;

        /// <summary>The round the review belongs to.</summary>
        [JsonProperty("versionNo")]
        public int VersionNo { get; set; }

        /// <summary>The set's current round; read for <see cref="Current"/> only.</summary>
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public int Round { get; set; }

        /// <summary>
        /// Whether the review belongs to the set's current round. False once the owner uploads a newer version: the review
        /// is then read-only (no flag can be added, edited, withdrawn or answered), so its post is frozen.
        /// </summary>
        [JsonProperty("current")]
        public bool Current => Round > 0 && VersionNo == Round;

        /// <summary>
        /// Deleted by its author or a moderator, or delisted because its author is restricted (the listing's rule): the
        /// bot takes its post down.
        /// </summary>
        [JsonProperty("deleted")]
        public bool Deleted { get; set; }

        /// <summary>Hidden from the owner's tray. The owner's own view; the post stays.</summary>
        [JsonProperty("hidden")]
        public bool Hidden { get; set; }

        /// <summary>
        /// The review's first change, its submission. Null for a review submitted before the change log existed. The bot
        /// posts only reviews whose first change is past the point it went live from.
        /// </summary>
        [JsonProperty("firstChangeId")]
        public long? FirstChangeId { get; set; }

        [JsonProperty("flags")]
        public List<FlagState> Flags { get; set; } = [];
    }

    /// <summary>One flag as it stands now, withdrawn ones included. Mapped by NAME.</summary>
    public sealed class FlagState
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public long ReviewId { get; set; }

        /// <summary>Null for a whole-set or setting flag.</summary>
        [JsonProperty("beatmapId")]
        public long? BeatmapId { get; set; }

        /// <summary>The difficulty's name now (a new upload can rename it); null for a whole-set or setting flag.</summary>
        [JsonProperty("difficulty")]
        public string? Difficulty { get; set; }

        /// <summary>The difficulty's star rating, which orders the difficulties as the editor does; null as above.</summary>
        [JsonProperty("difficultyRating")]
        public double? DifficultyRating { get; set; }

        [JsonProperty("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonProperty("severity")]
        public string Severity { get; set; } = string.Empty;

        [JsonProperty("scope")]
        public string Scope { get; set; } = string.Empty;

        [JsonProperty("part")]
        public string? Part { get; set; }

        /// <summary>From 0; the editor shows it from 1.</summary>
        [JsonProperty("lineIndex")]
        public int? LineIndex { get; set; }

        [JsonProperty("lineCount")]
        public int? LineCount { get; set; }

        [JsonProperty("unitIndex")]
        public int? UnitIndex { get; set; }

        /// <summary>From 0; the editor shows it from 1.</summary>
        [JsonProperty("boundaryIndex")]
        public int? BoundaryIndex { get; set; }

        [JsonProperty("wordText")]
        public string? WordText { get; set => field = value == null ? null : Packages.Lyrics.Typeability.Escape(value); } // shown as is

        /// <summary>The time of the flagged spot: a word's start, end or cut, or a line's start.</summary>
        [JsonProperty("anchorMs")]
        public double? AnchorMs { get; set; }

        [JsonProperty("wordStartMs")]
        public double? WordStartMs { get; set; }

        [JsonProperty("wordEndMs")]
        public double? WordEndMs { get; set; }

        [JsonProperty("targetMs")]
        public double? TargetMs { get; set; }

        [JsonProperty("targetCount")]
        public int? TargetCount { get; set; }

        [JsonProperty("targetSplit")]
        public string? TargetSplit { get; set => field = value == null ? null : Packages.Lyrics.Typeability.Escape(value); }

        /// <summary>The reviewer's note, or their comment on a timing flag.</summary>
        [JsonProperty("text")]
        public string? Text { get; set; }

        /// <summary>The owner's answer as last announced, <c>open</c> before: an unannounced one is never sent.</summary>
        [JsonProperty("status")]
        public string Status { get; set; } = string.Empty;

        [JsonProperty("resolutionNote")]
        public string? ResolutionNote { get; set; }

        [JsonProperty("withdrawn")]
        public bool Withdrawn { get; set; }

        [JsonProperty("settingScreen")]
        public string? SettingScreen { get; set; }

        [JsonProperty("settingKey")]
        public string? SettingKey { get; set; }

        [JsonProperty("settingLabel")]
        public string? SettingLabel { get; set; }

        /// <summary>Which submission of the review placed it, from 1.</summary>
        [JsonProperty("batch")]
        public int Batch { get; set; }
    }
}
