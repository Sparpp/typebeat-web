using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;

namespace Typebeat.Web.Social;

/// <summary>
/// The game's friends, which on this server ARE the website's player follows (<c>user_follows</c>,
/// kind <c>'user'</c>, 023_follows.sql): a row is who, whom and when, one way, and a friendship is
/// MUTUAL when the row exists both ways, derived on read and never stored. Following someone on the
/// site makes them a friend in game and the reverse, so both write paths (the game's
/// <c>POST /api/v2/friends</c> and the profile's Follow button) go through <see cref="CheckAddAsync"/>
/// and share one list size limit and one rate limit.
///
/// <para>A restricted or deleted account is never anyone's friend as far as any reader is concerned: it
/// is not listed, cannot be added, and (its bearer resolving to nobody) cannot add. Its rows are kept, as
/// every other surface keeps a restricted player's data, and come back if the restriction is lifted.</para>
/// </summary>
public static class Friends
{
    /// <summary>
    /// The most friends a player may have. osu-web's limit for a player without supporter (its
    /// <c>maxFriends</c>), which is every player here: the server reports nobody as a supporter. It
    /// bounds the friends list the game fetches at every login and the friend presence groups the
    /// metadata hub keeps per connection. Counts visible friends only, so a friend who is restricted
    /// does not hold a slot the player cannot see to free.
    /// </summary>
    public const int MAX_FRIENDS = 250;

    /// <summary>
    /// How many NEW friends a player may add per <see cref="ADD_WINDOW"/>. Adding one in the game
    /// means opening that player's profile and pressing its button, so a person never gets near 20 in
    /// ten minutes (one every thirty seconds, sustained); a script adding everyone it can find, to
    /// inflate follower counts or churn friend lists, is held to 120 adds an hour. Re-adding a friend
    /// already listed changes nothing and costs nothing.
    /// </summary>
    public const int ADDS_PER_WINDOW = 20;

    public static readonly TimeSpan ADD_WINDOW = TimeSpan.FromMinutes(10);

    /// <summary>Shown when the list is full, by the game and on the profile page.</summary>
    public const string TOO_MANY_MESSAGE = "Follow limit reached";

    public const string RATE_LIMITED_MESSAGE = "You are following people too quickly. Please wait a few minutes and try again";

    /// <summary>Per player, in memory: the app is one container.</summary>
    internal static readonly FixedWindowLimiter AddLimiter = new(ADDS_PER_WINDOW, ADD_WINDOW);

    public enum AddRefusal
    {
        None,
        TooMany,
        RateLimited,
    }

    /// <summary>
    /// Whether <paramref name="userId"/> may add <paramref name="targetId"/> now, consuming one of the
    /// rate limit's permits when the add would make a new friend. The caller has already refused a
    /// self add and a target that cannot be followed.
    /// </summary>
    public static async Task<AddRefusal> CheckAddAsync(NpgsqlConnection conn, long userId, long targetId, CancellationToken ct = default)
    {
        var state = await conn.QuerySingleAsync<(bool Already, int Count)>(new CommandDefinition(
            """
            SELECT EXISTS (SELECT 1 FROM user_follows
                           WHERE follower_id = @userId AND followee_id = @targetId AND kind = 'user'),
                   (SELECT count(*)::int FROM user_follows f
                    JOIN users u ON u.id = f.followee_id
                    WHERE f.follower_id = @userId AND f.kind = 'user' AND NOT u.restricted AND u.deleted_at IS NULL)
            """,
            new { userId, targetId }, cancellationToken: ct));

        if (state.Already)
            return AddRefusal.None;

        if (state.Count >= MAX_FRIENDS)
            return AddRefusal.TooMany;

        if (!AddLimiter.Allow("u:" + userId.ToString(CultureInfo.InvariantCulture)))
            return AddRefusal.RateLimited;

        return AddRefusal.None;
    }

    /// <summary>The visible accounts: what every friend read joins through.</summary>
    internal const string VISIBLE = "NOT {0}.restricted AND {0}.deleted_at IS NULL";

    internal static string Visible(string alias) => string.Format(CultureInfo.InvariantCulture, VISIBLE, alias);
}

/// <summary>
/// The question another component asks of the friends graph (the metadata hub's friend presence, an
/// invite rule): who a player's friends are, and whether two players are friends, one way or both. Every
/// answer leaves restricted and deleted accounts out, on either side. Production is
/// <see cref="PgFriendships"/>.
/// </summary>
public interface IFriendships
{
    /// <summary>The players <paramref name="userId"/> has added, visible ones only, never themselves.</summary>
    Task<int[]> FriendIdsAsync(int userId);

    /// <summary>Whether <paramref name="userId"/> has added <paramref name="targetId"/> (one way).</summary>
    Task<bool> IsFriendAsync(int userId, int targetId);

    /// <summary>Whether each has added the other.</summary>
    Task<bool> AreMutualAsync(int userId, int otherId);
}

/// <summary>The production <see cref="IFriendships"/>, over <c>user_follows</c>.</summary>
public sealed class PgFriendships(Db db) : IFriendships
{
    /// <summary>
    /// The most friend ids one read returns. Follows made on the website before the list had a limit
    /// can exceed <see cref="Friends.MAX_FRIENDS"/>; this still bounds what the metadata hub keeps per
    /// connection.
    /// </summary>
    public const int MAX_READ = Friends.MAX_FRIENDS * 4;

    public async Task<int[]> FriendIdsAsync(int userId)
    {
        await using var conn = await db.OpenAsync();

        var ids = await conn.QueryAsync<long>(
            $"""
             SELECT f.followee_id
             FROM user_follows f
             JOIN users u ON u.id = f.followee_id
             JOIN users me ON me.id = f.follower_id
             WHERE f.follower_id = @userId AND f.kind = 'user' AND f.followee_id <> f.follower_id
               AND {Friends.Visible("u")} AND {Friends.Visible("me")}
             ORDER BY f.followee_id
             LIMIT @limit
             """,
            new { userId = (long)userId, limit = MAX_READ });

        return ids.Select(id => (int)id).ToArray();
    }

    public Task<bool> IsFriendAsync(int userId, int targetId) => followsAsync(userId, targetId, both: false);

    public Task<bool> AreMutualAsync(int userId, int otherId) => followsAsync(userId, otherId, both: true);

    private async Task<bool> followsAsync(int a, int b, bool both)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<bool>(
            $"""
             SELECT EXISTS (SELECT 1 FROM user_follows WHERE follower_id = @a AND followee_id = @b AND kind = 'user')
                    AND (NOT @both OR EXISTS (SELECT 1 FROM user_follows WHERE follower_id = @b AND followee_id = @a AND kind = 'user'))
                    AND EXISTS (SELECT 1 FROM users u WHERE u.id = @a AND {Friends.Visible("u")})
                    AND EXISTS (SELECT 1 FROM users u WHERE u.id = @b AND {Friends.Visible("u")})
             """,
            new { a = (long)a, b = (long)b, both });
    }
}
