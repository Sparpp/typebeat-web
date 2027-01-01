using System.Globalization;
using Dapper;
using Npgsql;

namespace Typebeat.Web.Social;

/// <summary>
/// The map page's comments section as it lists them: the set's comments (<see cref="BeatmapsetComments"/>) and the danmu
/// on its difficulties (<see cref="Danmu"/>) in one list, oldest first by when each was posted, keyset-paged
/// <see cref="BeatmapsetComments.PageSize"/> at a time. A comment is listed by <see cref="BeatmapsetComments.VisibleSql"/>,
/// a danmu by <see cref="Danmu.MapPageSql"/> on a difficulty that is on the map (<c>filename IS NOT NULL</c>).
///
/// <para>The order is (posted at, kind, id), comments before danmu posted at the same instant, and a <see cref="Cursor"/>
/// carries all three: a danmu posted again takes a new id and drops its old one, so a place in the list cannot be
/// looked up from a row that may be gone.</para>
/// </summary>
public static class CommentThread
{
    /// <summary>A comment's kind in the order, and in a <see cref="Cursor"/>.</summary>
    public const int COMMENT = 0;

    /// <summary>A danmu's kind in the order, and in a <see cref="Cursor"/>.</summary>
    public const int DANMU = 1;

    /// <summary>
    /// One page, oldest first: the rows after <paramref name="after"/> (from the start when null), at most
    /// <paramref name="limit"/>. <paramref name="viewerId"/> is the reader, 0 for a guest.
    /// </summary>
    public static async Task<List<Entry>> ListAsync(
        NpgsqlConnection conn, long setId, long viewerId, Cursor? after, int limit, CancellationToken ct = default)
        => (await queryAsync(conn, setId, viewerId, after, forward: true, offset: 0, limit, ct)).Select(r => r.ToEntry()).ToList();

    /// <summary>
    /// The cursor of the page that ends with the comment: the place of the row <see cref="BeatmapsetComments.PageSize"/>
    /// rows before it, as <paramref name="viewerId"/> reads the list. Null when the comment is on the first page, or is not
    /// on this set.
    /// </summary>
    public static async Task<Cursor?> PageEndingWithAsync(
        NpgsqlConnection conn, long setId, long commentId, long viewerId, CancellationToken ct = default)
    {
        if (await placeOfCommentAsync(conn, setId, commentId, ct) is not { } place)
            return null;

        var rows = await queryAsync(conn, setId, viewerId, place, forward: false, offset: BeatmapsetComments.PageSize - 1, limit: 1, ct);
        return rows.Count > 0 ? rows[0].Position : null;
    }

    /// <summary>
    /// The place a <c>comments_after</c> link asks for. Besides a <see cref="Cursor"/>, it takes the plain comment id the
    /// list's links carried before danmu joined it, meaning the place of that comment on this set. Anything else, and an
    /// id that is no comment on this set, is the start.
    /// </summary>
    public static async Task<Cursor?> ResolveAsync(NpgsqlConnection conn, long setId, string? text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        if (Cursor.TryParse(text, out var cursor))
            return cursor;

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long commentId)
            ? await placeOfCommentAsync(conn, setId, commentId, ct)
            : null;
    }

    /// <summary>
    /// A comment's place in the list, whether it is listed or not (a deleted comment keeps its row, so an old link to the
    /// page after it still finds it); null when there is no such comment on the set.
    /// </summary>
    private static async Task<Cursor?> placeOfCommentAsync(NpgsqlConnection conn, long setId, long commentId, CancellationToken ct)
        => await conn.ExecuteScalarAsync<DateTime?>(
                new CommandDefinition(
                    "SELECT created_at FROM beatmapset_comments WHERE id = @commentId AND set_id = @setId",
                    new { commentId, setId }, cancellationToken: ct)) is { } at
            ? new Cursor(at, COMMENT, commentId)
            : null;

    /// <summary>
    /// The listed rows on one side of <paramref name="from"/> (all of them when null), nearest first: after it, oldest first,
    /// when <paramref name="forward"/>; before it, newest first, otherwise.
    /// </summary>
    private static async Task<List<row>> queryAsync(
        NpgsqlConnection conn, long setId, long viewerId, Cursor? from, bool forward, int offset, int limit, CancellationToken ct)
    {
        string compare = forward ? ">" : "<";
        string order = forward ? "ASC" : "DESC";
        string comments = from is null ? "" : $"AND (c.created_at, {COMMENT}, c.id) {compare} (@at, @kind, @id)";
        string danmu = from is null ? "" : $"AND (d.created_at, {DANMU}, d.id) {compare} (@at, @kind, @id)";

        // Each side brings no more rows than the page can take from it.
        return (await conn.QueryAsync<row>(
            new CommandDefinition(
                $"""
                 SELECT * FROM (
                     (SELECT {COMMENT}                    AS Kind,
                             c.id                         AS Id,
                             c.user_id                    AS UserId,
                             u.username::text             AS Username,
                             u.avatar_key                 AS AvatarKey,
                             c.body                       AS Text,
                             c.created_at                 AS CreatedAt,
                             u.country_code::text         AS CountryCode,
                             NULL::text                   AS Difficulty,
                             NULL::double precision       AS Stars
                      FROM beatmapset_comments c
                      JOIN users u ON u.id = c.user_id
                      WHERE c.set_id = @setId AND {BeatmapsetComments.VisibleSql} {comments}
                      ORDER BY c.created_at {order}, c.id {order}
                      LIMIT @take)
                     UNION ALL
                     (SELECT {DANMU}, d.id, d.user_id, u.username::text, u.avatar_key, d.text, d.created_at,
                             u.country_code::text, bm.version_name, bm.difficulty_rating
                      FROM danmu d
                      JOIN beatmaps bm ON bm.id = d.beatmap_id
                      JOIN users u ON u.id = d.user_id
                      WHERE bm.set_id = @setId AND bm.filename IS NOT NULL AND {Danmu.MapPageSql} {danmu}
                      ORDER BY d.created_at {order}, d.id {order}
                      LIMIT @take)
                 ) listed
                 ORDER BY listed.createdat {order}, listed.kind {order}, listed.id {order}
                 OFFSET @offset LIMIT @limit
                 """,
                new
                {
                    setId,
                    viewerId,
                    at = from?.At ?? DateTime.UnixEpoch,
                    kind = from?.Kind ?? 0,
                    id = from?.Id ?? 0,
                    offset,
                    limit,
                    take = offset + limit,
                },
                cancellationToken: ct))).ToList();
    }

    /// <summary>
    /// A place in the list: just after the row of <see cref="Kind"/> with <see cref="Id"/>, posted at <see cref="At"/>.
    /// In a link it reads as the kind's letter, the id, a dot and the time in microseconds since 1970 (<c>d45.1798761600123456</c>).
    /// </summary>
    public readonly record struct Cursor(DateTime At, int Kind, long Id)
    {
        // Postgres keeps a time to the microsecond, ten DateTime ticks.
        private const long ticks_per_microsecond = 10;

        public string Format()
        {
            long micros = (At.Ticks - DateTime.UnixEpoch.Ticks) / ticks_per_microsecond;
            return (Kind == DANMU ? "d" : "c")
                   + Id.ToString(CultureInfo.InvariantCulture) + "."
                   + micros.ToString(CultureInfo.InvariantCulture);
        }

        public static bool TryParse(string? text, out Cursor cursor)
        {
            cursor = default;

            if (string.IsNullOrEmpty(text) || text.Length < 4)
                return false;

            int kind = text[0] switch
            {
                'c' => COMMENT,
                'd' => DANMU,
                _ => -1,
            };

            int dot = text.IndexOf('.');

            if (kind < 0 || dot < 2
                || !long.TryParse(text.AsSpan(1, dot - 1), NumberStyles.None, CultureInfo.InvariantCulture, out long id)
                || !long.TryParse(text.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long micros))
                return false;

            long maxMicros = (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / ticks_per_microsecond;

            if (micros > maxMicros)
                return false;

            cursor = new Cursor(new DateTime(DateTime.UnixEpoch.Ticks + micros * ticks_per_microsecond, DateTimeKind.Utc), kind, id);
            return true;
        }
    }

    /// <summary>One row of the list: a comment or a danmu, and its place.</summary>
    public sealed record Entry(CommentRowModel? Comment, DanmuRowModel? Danmu, Cursor Position);

    // As the query reads it; settable properties, so the columns bind by name.
    private sealed class row
    {
        public int Kind { get; set; }
        public long Id { get; set; }
        public long UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string? AvatarKey { get; set; }
        public string Text { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public string CountryCode { get; set; } = string.Empty;
        public string? Difficulty { get; set; }
        public double? Stars { get; set; }

        public Cursor Position => new(CreatedAt, Kind, Id);

        public Entry ToEntry() => Kind == DANMU
            ? new Entry(null, new DanmuRowModel(Id, UserId, Username, AvatarKey, Text, CreatedAt, CountryCode, Difficulty ?? string.Empty, Stars ?? 0), Position)
            : new Entry(new CommentRowModel(Id, UserId, Username, AvatarKey, Text, CreatedAt, CountryCode), null, Position);
    }
}

/// <summary>One rendered danmu in the map page's comment list (Pages/Shared/_DanmuRow.cshtml).</summary>
/// <param name="Difficulty">The name of the difficulty it was written on.</param>
/// <param name="Stars">That difficulty's star rating, for its colour.</param>
public sealed record DanmuRowModel(
    long Id, long UserId, string Username, string? AvatarKey, string Text, DateTime CreatedAt, string CountryCode,
    string Difficulty, double Stars)
{
    /// <summary>Uploaded avatar, or null for the initial-letter fallback.</summary>
    public string? AvatarUrl => AvatarKey is null ? null : $"/{AvatarKey}";

    /// <summary>Compact relative age (see <see cref="RelativeAge"/>).</summary>
    public string AgeLabel() => RelativeAge.Label(CreatedAt);
}
