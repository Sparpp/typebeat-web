using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Packages;

namespace Typebeat.Web.Social;

/// <summary>
/// Players the owner of a map gave a difficulty to (102_map_collaborators.sql). An open row is an invite until
/// accepted. Rights rest while the difficulty is off the map.
/// </summary>
public static class Collaborators
{
    /// <summary>
    /// Whether owners can invite. Off until the game update is out: older games cannot submit a map with collaborators.
    /// </summary>
    public const string Setting = "TYPEBEAT_COLLABORATORS";

    /// <summary>Invites per owner, keyed on their user id.</summary>
    public static readonly FixedWindowLimiter InviteLimiter = new(20, TimeSpan.FromHours(1));

    /// <summary>One player on one difficulty, invited or accepted. OnMap: whether the difficulty is on the map just now.</summary>
    public sealed record Row(long BeatmapId, string Difficulty, long UserId, string Username, bool Accepted, bool OnMap, bool Restricted)
    {
        /// <summary>Whether the difficulty is shown as "mapped by" them.</summary>
        public bool Credited => Accepted && OnMap && !Restricted;
    }

    /// <summary>Everyone invited to or given a difficulty of the set, also one off the map just now, hardest first.</summary>
    public static async Task<IReadOnlyList<Row>> ListAsync(NpgsqlConnection conn, long setId, CancellationToken ct)
        => (await conn.QueryAsync<Row>(new CommandDefinition(
            """
            SELECT c.beatmap_id AS BeatmapId, b.version_name AS Difficulty, c.user_id AS UserId,
                   u.username::text AS Username, c.accepted_at IS NOT NULL AS Accepted, b.filename IS NOT NULL AS OnMap, u.restricted AS Restricted
            FROM beatmap_collaborators c
            JOIN beatmaps b ON b.id = c.beatmap_id
            JOIN users u ON u.id = c.user_id
            WHERE b.set_id = @setId AND c.ended_at IS NULL AND u.deleted_at IS NULL
            ORDER BY b.difficulty_rating DESC, b.id, c.id
            """,
            new { setId }, cancellationToken: ct))).ToList();

    /// <summary>Whether <paramref name="userId"/> may invite to a set: its owner, while players can see it and invites are on.</summary>
    public static bool MayInvite(IConfiguration config, long ownerId, string status, long? userId)
        => userId == ownerId && BeatmapsetEndpoints.IsPublished(status) && Flags.IsEnabled(config, Setting);

    /// <summary>
    /// Invites a player to a difficulty and notifies them, in one statement. The caller has checked that
    /// <paramref name="ownerId"/> may invite, so a refused caller never burns invite budget.
    /// </summary>
    /// <returns>Null when done, else why not, for the owner to read.</returns>
    public static async Task<string?> InviteAsync(
        NpgsqlConnection conn, long setId, long beatmapId, long ownerId, string username, CancellationToken ct)
    {
        if (!InviteLimiter.Allow(ownerId.ToString(CultureInfo.InvariantCulture)))
            return "Too many invites, try again in an hour";

        bool? live = await conn.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT filename IS NOT NULL FROM beatmaps WHERE id = @beatmapId AND set_id = @setId",
            new { beatmapId, setId }, cancellationToken: ct));

        if (live is null)
            return "That difficulty isn't part of this map";
        if (live is false)
            return "That difficulty is no longer on the map";

        var player = await conn.QuerySingleOrDefaultAsync<(long Id, bool Restricted, bool Deleted)?>(new CommandDefinition(
            "SELECT id, restricted, deleted_at IS NOT NULL FROM users WHERE username = @username::citext",
            new { username = username.Trim() }, cancellationToken: ct));

        // a restricted player's profile is hidden, so the name is as good as unknown.
        if (player is not { Restricted: false } found)
            return "There is no player with that name";
        if (found.Id == ownerId)
            return "This map is already yours";
        if (found.Deleted)
            return "That account was deleted";

        int invited = await conn.ExecuteAsync(new CommandDefinition(
            $"""
             WITH invited AS (
                 INSERT INTO beatmap_collaborators (beatmap_id, user_id)
                 VALUES (@beatmapId, @userId)
                 ON CONFLICT (beatmap_id, user_id) WHERE ended_at IS NULL DO NOTHING
                 RETURNING user_id
             )
             INSERT INTO user_notifications (user_id, kind, set_id, actor_id)
             SELECT user_id, '{Notifications.CollaboratorInviteKind}', @setId, @ownerId FROM invited
             ON CONFLICT (user_id, set_id, actor_id, kind)
                 WHERE kind IN ('{Notifications.CollaboratorInviteKind}', '{Notifications.CollaboratorUploadKind}') AND read_at IS NULL
                 DO UPDATE SET created_at = now()
             """,
            new { beatmapId, userId = found.Id, setId, ownerId }, cancellationToken: ct));

        return invited > 0 ? null : "That player already has this difficulty or an invite to it";
    }

    /// <summary>
    /// Accepts the player's own open invite. False, changing nothing, when there is none, the difficulty is off
    /// the map or the map was taken down.
    /// </summary>
    public static async Task<bool> AcceptAsync(NpgsqlConnection conn, long setId, long beatmapId, long userId, CancellationToken ct)
        => await reindexingAsync(conn, setId, async () => await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE beatmap_collaborators c
            SET accepted_at = now()
            FROM beatmaps b
            JOIN beatmapsets s ON s.id = b.set_id
            WHERE b.id = c.beatmap_id AND b.set_id = @setId AND s.status NOT IN ('removed', 'deleted')
              AND b.filename IS NOT NULL
              AND c.beatmap_id = @beatmapId AND c.user_id = @userId AND c.accepted_at IS NULL
            """,
            new { setId, beatmapId, userId }, cancellationToken: ct)) > 0, ct);

    /// <summary>
    /// Takes a player off a difficulty: declining or cancelling an invite deletes it, leaving or being
    /// removed ends the row. False, changing nothing, when there is no open row or
    /// <paramref name="actorId"/> is neither the player nor the set's owner.
    /// </summary>
    public static Task<bool> EndAsync(
        NpgsqlConnection conn, long setId, long beatmapId, long userId, long actorId, CancellationToken ct)
        => reindexingAsync(conn, setId, () => endAsync(conn, setId, beatmapId, userId, actorId, ct), ct);

    /// <summary>
    /// Makes a change and rebuilds the set's search text. The set is locked first, since the rebuild reads as of its
    /// own statement and must not miss an upload under way.
    /// </summary>
    private static async Task<bool> reindexingAsync(NpgsqlConnection conn, long setId, Func<Task<bool>> change, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(
            "SELECT 1 FROM beatmapsets WHERE id = @setId FOR NO KEY UPDATE", new { setId }, tx, cancellationToken: ct));

        if (!await change())
            return false;

        await conn.ExecuteAsync(new CommandDefinition(
            $"UPDATE beatmapsets s SET search = {PackageIngest.SearchVectorSql} WHERE s.id = @setId",
            new { setId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return true;
    }

    private static async Task<bool> endAsync(
        NpgsqlConnection conn, long setId, long beatmapId, long userId, long actorId, CancellationToken ct)
    {
        const string open_and_theirs =
            """
            b.id = c.beatmap_id AND b.set_id = @setId AND c.beatmap_id = @beatmapId AND c.user_id = @userId
            AND c.ended_at IS NULL AND @actorId IN (c.user_id, s.owner_id)
            """;

        var args = new { setId, beatmapId, userId, actorId };

        int deleted = await conn.ExecuteAsync(new CommandDefinition(
            $"""
             DELETE FROM beatmap_collaborators c
             USING beatmaps b
             JOIN beatmapsets s ON s.id = b.set_id
             WHERE {open_and_theirs} AND c.accepted_at IS NULL
             """,
            args, cancellationToken: ct));

        return deleted > 0 || await conn.ExecuteAsync(new CommandDefinition(
            $"""
             UPDATE beatmap_collaborators c
             SET ended_at = now()
             FROM beatmaps b
             JOIN beatmapsets s ON s.id = b.set_id
             WHERE {open_and_theirs} AND c.accepted_at IS NOT NULL
             """,
            args, cancellationToken: ct)) > 0;
    }

    /// <summary>
    /// Whether a submit must name the version its copy came from: while anyone has a difficulty, and after they left
    /// until the owner uploads over their last version.
    /// </summary>
    public static Task<bool> ChecksVersionAsync(NpgsqlConnection conn, long setId, NpgsqlTransaction? tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (
                SELECT 1
                FROM beatmap_collaborators c
                JOIN beatmaps b ON b.id = c.beatmap_id
                JOIN beatmapsets s ON s.id = b.set_id
                JOIN users u ON u.id = c.user_id
                WHERE b.set_id = @setId AND c.accepted_at IS NOT NULL
                  AND ((c.ended_at IS NULL AND u.deleted_at IS NULL)
                       OR (c.user_id <> s.owner_id
                           AND c.user_id = (SELECT v.uploader_id
                                            FROM set_versions v
                                            WHERE v.set_id = @setId AND v.uploader_id IS NOT NULL
                                            ORDER BY v.version_no DESC
                                            LIMIT 1))))
            """,
            new { setId }, tx, cancellationToken: ct));

    /// <summary>
    /// SQL: whether the player ever accepted a difficulty of the set, ended since or not, or had by the time
    /// <paramref name="by"/>. The arguments are SQL expressions, here and in <see cref="InvolvedSql"/>.
    /// </summary>
    public static string EverAcceptedSql(string user, string set, string by = "'infinity'")
        => $"""
            EXISTS (SELECT 1 FROM beatmap_collaborators ec JOIN beatmaps eb ON eb.id = ec.beatmap_id
                    WHERE eb.set_id = {set} AND ec.user_id = {user} AND ec.accepted_at <= {by})
            """;

    /// <summary>
    /// SQL: whether the player may not judge the set: its owner, whoever ever accepted a difficulty of it or uploaded a version.
    /// </summary>
    public static string InvolvedSql(string user, string set)
        => $"""
            (EXISTS (SELECT 1 FROM beatmapsets io WHERE io.id = {set} AND io.owner_id = {user})
             OR {EverAcceptedSql(user, set)}
             OR EXISTS (SELECT 1 FROM set_versions iv WHERE iv.set_id = {set} AND iv.uploader_id = {user}))
            """;

    /// <summary>Whether the player worked on the set (<see cref="InvolvedSql"/>).</summary>
    public static Task<bool> IsInvolvedAsync(NpgsqlConnection conn, long setId, long userId, NpgsqlTransaction? tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            $"SELECT {InvolvedSql("@userId", "@setId")}", new { setId, userId }, tx, cancellationToken: ct));

    /// <summary>
    /// Whether the player has accepted a difficulty, also one off the map just now (unlike <see cref="GivenToAsync"/>).
    /// </summary>
    public static Task<bool> HasAcceptedAsync(NpgsqlConnection conn, long setId, long userId, NpgsqlTransaction? tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (
                SELECT 1 FROM beatmap_collaborators c JOIN beatmaps b ON b.id = c.beatmap_id
                WHERE b.set_id = @setId AND c.user_id = @userId AND c.accepted_at IS NOT NULL AND c.ended_at IS NULL)
            """,
            new { setId, userId }, tx, cancellationToken: ct));

    /// <summary>The set's live difficulties this player accepted.</summary>
    public static Task<long[]> GivenToAsync(NpgsqlConnection conn, long setId, long userId, NpgsqlTransaction? tx, CancellationToken ct)
        => givenAsync(conn, setId, userId, false, tx, ct);

    /// <summary>The set's difficulties somebody accepted, also those off the map, which an upload may bring back.</summary>
    public static Task<long[]> GivenOrRestingAsync(NpgsqlConnection conn, long setId, NpgsqlTransaction? tx, CancellationToken ct)
        => givenAsync(conn, setId, null, true, tx, ct);

    private static async Task<long[]> givenAsync(
        NpgsqlConnection conn, long setId, long? userId, bool resting, NpgsqlTransaction? tx, CancellationToken ct)
        => (await conn.QueryAsync<long>(new CommandDefinition(
            """
            SELECT DISTINCT b.id
            FROM beatmap_collaborators c
            JOIN beatmaps b ON b.id = c.beatmap_id
            JOIN users u ON u.id = c.user_id
            WHERE b.set_id = @setId AND (@resting OR b.filename IS NOT NULL)
              AND c.accepted_at IS NOT NULL AND c.ended_at IS NULL AND u.deleted_at IS NULL
              AND (@userId::bigint IS NULL OR c.user_id = @userId)
            ORDER BY b.id
            """,
            new { setId, userId, resting }, tx, cancellationToken: ct))).ToArray();
}
