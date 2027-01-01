using Dapper;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Social;

/// <summary>
/// Danmu (<c>danmu</c>, 108_danmu.sql): the short comments players post during a play of a difficulty, at the
/// beatmap time their box opened, which fly across the top of the screen at that time in later plays of it. A player
/// has up to <see cref="MAX_PER_PLAYER"/> on a difficulty; posting another replaces their oldest. ("Comments" are the map
/// page's, <see cref="BeatmapsetComments"/>.)
///
/// <para>A new one is <see cref="HELD"/>: nobody but its author sees it until it is looked at, and then it is
/// <see cref="SHOWN"/> or <see cref="REFUSED"/>. A deleted account's are hidden (<c>hidden_at</c>), not removed.</para>
/// </summary>
public static class Danmu
{
    public const string HELD = "held";
    public const string SHOWN = "shown";
    public const string REFUSED = "refused";

    /// <summary>How many danmu a player may have on one difficulty, whatever their state. One more takes the oldest's place.</summary>
    public const int MAX_PER_PLAYER = 5;

    /// <summary>A play's score token names the difficulty a danmu is posted on for this long after the play began.</summary>
    public static readonly TimeSpan TOKEN_LIFETIME = TimeSpan.FromHours(6);

    /// <summary>The earliest and latest beatmap times a danmu may be placed at, in milliseconds.</summary>
    public const int MIN_TIME_MS = -60_000;

    public const int MAX_TIME_MS = 3_600_000;

    /// <summary>
    /// A player's posting budget: <see cref="POSTS_PER_WINDOW"/> in <see cref="POST_WINDOW"/>. A player
    /// keeps <see cref="MAX_PER_PLAYER"/> on a difficulty, so an honest one posts a few times a play at most.
    /// </summary>
    public const int POSTS_PER_WINDOW = 10;

    public static readonly TimeSpan POST_WINDOW = TimeSpan.FromMinutes(10);

    public static FixedWindowLimiter PostLimiter { get; } = new FixedWindowLimiter(POSTS_PER_WINDOW, POST_WINDOW);

    /// <summary>The held ones the feed serves at once, by default and at most.</summary>
    public const int DEFAULT_HELD_LIMIT = 50;

    public const int MAX_HELD_LIMIT = 200;

    /// <summary>
    /// A difficulty's danmu as a play reads them, in time order: the shown ones, and the reader's own while it is held.
    /// Refused and hidden ones are left out, and so are restricted authors, authors the reader has blocked, and
    /// <paramref name="excludeUserId"/> (a replay's own player, whose danmu the replay shows as it was typed).
    /// <paramref name="readerId"/> is null for a guest.
    /// </summary>
    public static async Task<List<DanmuWire>> ListAsync(NpgsqlConnection conn, long beatmapId, long? readerId, long? excludeUserId, CancellationToken ct = default)
        => (await conn.QueryAsync<DanmuWire>(new CommandDefinition(
            """
            SELECT d.id AS Id, d.time_ms AS Time, d.text AS Text, d.user_id = @readerId AS Own
            FROM danmu d
            JOIN users u ON u.id = d.user_id
            WHERE d.beatmap_id = @beatmapId
              AND d.hidden_at IS NULL
              AND NOT u.restricted
              AND (d.state = 'shown' OR (d.state = 'held' AND d.user_id = @readerId))
              AND d.user_id <> @excludeUserId
              AND NOT EXISTS (SELECT 1 FROM user_blocks b WHERE b.user_id = @readerId AND b.target_id = d.user_id)
            ORDER BY d.time_ms, d.id
            """,
            // Account ids start at 1, so 0 stands for nobody.
            new { beatmapId, readerId = readerId ?? 0, excludeUserId = excludeUserId ?? 0 }, cancellationToken: ct))).ToList();

    /// <summary>
    /// The danmu the map page lists among its comments (<see cref="CommentThread"/>), as a condition on <c>d</c> (the
    /// danmu) and <c>u</c> (its author), with <c>@viewerId</c> the reader, 0 for a guest: the shown ones, by authors who
    /// are not restricted and whom the reader has not blocked. The rules of <see cref="ListAsync"/>, without the
    /// reader's own held ones.
    /// </summary>
    public const string MapPageSql =
        """
        d.state = 'shown'
        AND d.hidden_at IS NULL
        AND NOT u.restricted
        AND NOT EXISTS (SELECT 1 FROM user_blocks ub WHERE ub.user_id = @viewerId AND ub.target_id = d.user_id)
        """;

    /// <summary>
    /// Stores a danmu of the player's on the difficulty and holds it, and removes their oldest there past
    /// <see cref="MAX_PER_PLAYER"/>, answering its id and how many went. Each has an id of its own, so a look at a removed
    /// one can never show a later text.
    /// </summary>
    public static async Task<(long Id, int Erased)> PostAsync(NpgsqlConnection conn, long userId, long beatmapId, int timeMs, string text, CancellationToken ct = default)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);

        // One at a time for a player and difficulty, so that two sent at once cannot both be let in as the last one.
        await conn.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('danmu:' || @userId || ':' || @beatmapId, 0))",
            new { userId, beatmapId }, tx, cancellationToken: ct));

        long id = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO danmu (user_id, beatmap_id, time_ms, text) VALUES (@userId, @beatmapId, @timeMs, @text) RETURNING id",
            new { userId, beatmapId, timeMs, text }, tx, cancellationToken: ct));

        int erased = await conn.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM danmu WHERE id IN
                (SELECT id FROM danmu WHERE user_id = @userId AND beatmap_id = @beatmapId ORDER BY id DESC OFFSET @max)
            """,
            new { userId, beatmapId, max = MAX_PER_PLAYER }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (id, erased);
    }

    /// <summary>
    /// Whether <paramref name="scoreTokenId"/> is one of <paramref name="userId"/>'s plays of
    /// <paramref name="beatmapId"/> that began within <see cref="TOKEN_LIFETIME"/> (a solo or a room play alike).
    /// </summary>
    public static Task<bool> IsPlayOfAsync(NpgsqlConnection conn, long scoreTokenId, long userId, long beatmapId, CancellationToken ct = default)
        => conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (SELECT 1 FROM score_tokens
                           WHERE id = @scoreTokenId AND user_id = @userId AND beatmap_id = @beatmapId
                             AND created_at > now() - @lifetime)
            """,
            new { scoreTokenId, userId, beatmapId, lifetime = TOKEN_LIFETIME }, cancellationToken: ct));

    /// <summary>The state of one of the author's danmu, or null when it is not theirs (or not there).</summary>
    public static Task<string?> StateOfAsync(NpgsqlConnection conn, long danmuId, long authorId, CancellationToken ct = default)
        => conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT state FROM danmu WHERE id = @danmuId AND user_id = @authorId AND hidden_at IS NULL",
            new { danmuId, authorId }, cancellationToken: ct));

    // ---------------------------------------------------------------------------------------------
    // Moderation.
    // ---------------------------------------------------------------------------------------------

    /// <summary>The held danmu, oldest first, with who wrote them and on which difficulty.</summary>
    public static async Task<List<HeldDanmuWire>> HeldAsync(NpgsqlConnection conn, int limit, CancellationToken ct = default)
        => (await conn.QueryAsync<HeldDanmuWire>(new CommandDefinition(
            $"""
             SELECT d.id AS Id, d.user_id AS UserId, u.username::text AS Username, d.beatmap_id AS BeatmapId,
                    b.set_id AS BeatmapsetId,
                    {MetadataDisplay.RomanizedSql("s", "artist")} AS Artist,
                    {MetadataDisplay.RomanizedSql("s", "title")} AS Title,
                    b.version_name AS Version, d.time_ms AS Time, d.text AS Text, d.created_at AS CreatedAt
             FROM danmu d
             JOIN users u       ON u.id = d.user_id
             JOIN beatmaps b    ON b.id = d.beatmap_id
             JOIN beatmapsets s ON s.id = b.set_id
             WHERE d.state = 'held' AND d.hidden_at IS NULL
             ORDER BY d.created_at, d.id
             LIMIT @limit
             """,
            new { limit }, cancellationToken: ct))).ToList();

    /// <summary>What a look at one danmu came to.</summary>
    public enum CheckOutcome
    {
        /// <summary>It was held, and now is not.</summary>
        Done,

        /// <summary>It is there but not held (shown, refused, or hidden), and was left as it is.</summary>
        NotHeld,

        /// <summary>There is no such danmu.</summary>
        Missing,
    }

    /// <summary>Shows a held danmu. Any other is left as it is.</summary>
    public static async Task<CheckOutcome> ReleaseAsync(NpgsqlConnection conn, long danmuId, CancellationToken ct = default)
    {
        int released = await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE danmu SET state = 'shown', checked_at = now() WHERE id = @danmuId AND state = 'held' AND hidden_at IS NULL",
            new { danmuId }, cancellationToken: ct));

        if (released > 0)
            return CheckOutcome.Done;

        return await existsAsync(conn, danmuId, ct) ? CheckOutcome.NotHeld : CheckOutcome.Missing;
    }

    /// <summary>
    /// Refuses a held danmu and silences its author in chat and danmu (<c>chat_silences</c>) for
    /// <paramref name="silence"/> from now, in one transaction, answering when the silence ends. Any other danmu is left
    /// as it is and silences nobody, so asking twice silences once.
    /// </summary>
    public static async Task<(CheckOutcome Outcome, DateTime? SilencedUntil)> RefuseAsync(NpgsqlConnection conn, long danmuId, TimeSpan silence, CancellationToken ct = default)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);

        long? authorId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
            "UPDATE danmu SET state = 'refused', checked_at = now() WHERE id = @danmuId AND state = 'held' AND hidden_at IS NULL RETURNING user_id",
            new { danmuId }, tx, cancellationToken: ct));

        if (authorId is not { } author)
            return (await existsAsync(conn, danmuId, ct, tx) ? CheckOutcome.NotHeld : CheckOutcome.Missing, null);

        DateTime endsAt = await conn.ExecuteScalarAsync<DateTime>(new CommandDefinition(
            "INSERT INTO chat_silences (user_id, ends_at) VALUES (@author, now() + @silence) RETURNING ends_at",
            new { author, silence }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (CheckOutcome.Done, endsAt);
    }

    private static Task<bool> existsAsync(NpgsqlConnection conn, long danmuId, CancellationToken ct, NpgsqlTransaction? tx = null)
        => conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM danmu WHERE id = @danmuId)", new { danmuId }, tx, cancellationToken: ct));

    // ---------------------------------------------------------------------------------------------
    // Wire.
    // ---------------------------------------------------------------------------------------------

    /// <summary>One danmu as a play reads it (the game's <c>APIDanmu</c>).</summary>
    public sealed class DanmuWire
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        /// <summary>Beatmap time in milliseconds.</summary>
        [JsonProperty("time")]
        public int Time { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; } = string.Empty;

        /// <summary>Whether the reader wrote it.</summary>
        [JsonProperty("own")]
        public bool Own { get; set; }
    }

    /// <summary>One held danmu, as the moderation feed serves it.</summary>
    public sealed class HeldDanmuWire
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        [JsonProperty("user_id")]
        public long UserId { get; set; }

        [JsonProperty("username")]
        public string Username { get; set; } = string.Empty;

        [JsonProperty("beatmap_id")]
        public long BeatmapId { get; set; }

        [JsonProperty("beatmapset_id")]
        public long BeatmapsetId { get; set; }

        [JsonProperty("artist")]
        public string Artist { get; set; } = string.Empty;

        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;

        [JsonProperty("version")]
        public string Version { get; set; } = string.Empty;

        [JsonProperty("time")]
        public int Time { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; } = string.Empty;

        [JsonProperty("created_at")]
        public DateTime CreatedAt { get; set; }
    }
}
