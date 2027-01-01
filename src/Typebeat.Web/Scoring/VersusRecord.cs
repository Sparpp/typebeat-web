using Dapper;
using Npgsql;

namespace Typebeat.Web.Scoring;

/// <summary>A player's Versus matches from the queue, the only ones that count.</summary>
public sealed record VersusRecord(int Wins, int Losses)
{
    /// <summary>Null for a player with no such match.</summary>
    public static async Task<VersusRecord?> OfAsync(NpgsqlConnection conn, long userId, CancellationToken ct = default)
        => await conn.QuerySingleOrDefaultAsync<VersusRecord>(new CommandDefinition(
            """
            SELECT (count(*) FILTER (WHERE p.outcome = 'win'))::int AS Wins, (count(*) FILTER (WHERE p.outcome = 'loss'))::int AS Losses
            FROM versus_match_players p
            JOIN versus_matches m ON m.id = p.match_id
            WHERE p.user_id = @userId AND m.from_queue
            HAVING count(*) > 0
            """,
            new { userId },
            cancellationToken: ct));
}
