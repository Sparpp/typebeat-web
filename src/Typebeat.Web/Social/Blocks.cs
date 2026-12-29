using Dapper;
using Npgsql;

namespace Typebeat.Web.Social;

/// <summary>
/// The players a player has blocked (<c>user_blocks</c>, 106_global_chat.sql), osu-web's foes: a block is
/// one way, and either way it stands between two players, neither can send the other a private message.
/// The game hides a blocked player's messages itself, from the list <c>GET blocks</c> gives it
/// (<see cref="Endpoints.BlockEndpoints"/>).
/// </summary>
public static class Blocks
{
    /// <summary>Whether either player has blocked the other.</summary>
    public static Task<bool> BetweenAsync(NpgsqlConnection conn, long a, long b, CancellationToken ct = default)
        => conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (SELECT 1 FROM user_blocks
                           WHERE (user_id = @a AND target_id = @b) OR (user_id = @b AND target_id = @a))
            """,
            new { a, b }, cancellationToken: ct));

    /// <summary>Blocks <paramref name="targetId"/>; blocking one already blocked changes nothing.</summary>
    public static Task AddAsync(NpgsqlConnection conn, long userId, long targetId, CancellationToken ct = default)
        => conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO user_blocks (user_id, target_id) VALUES (@userId, @targetId) ON CONFLICT DO NOTHING",
            new { userId, targetId }, cancellationToken: ct));

    /// <summary>Unblocks <paramref name="targetId"/>; unblocking one not blocked changes nothing.</summary>
    public static Task RemoveAsync(NpgsqlConnection conn, long userId, long targetId, CancellationToken ct = default)
        => conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM user_blocks WHERE user_id = @userId AND target_id = @targetId",
            new { userId, targetId }, cancellationToken: ct));
}
