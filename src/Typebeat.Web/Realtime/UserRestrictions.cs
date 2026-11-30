using Dapper;
using Typebeat.Web.Data;

namespace Typebeat.Web.Realtime;

/// <summary>
/// Whether a player is restricted NOW. A hub connection is only checked as it signs in
/// (<see cref="RealtimeAuth"/>), and it can live for hours, so the actions the game's server guards
/// against restriction (creating or joining a room, starting to watch someone) read it again at the
/// moment they run, as osu-server-spectator's <c>IsUserRestrictedAsync</c> does. Production is
/// <see cref="PgUserRestrictions"/>; the in-memory registry tests use a set of their own.
/// </summary>
public interface IUserRestrictions
{
    /// <summary>True for a restricted account. An id with no account is not restricted, as upstream.</summary>
    Task<bool> IsRestrictedAsync(int userId);
}

/// <summary>The production <see cref="IUserRestrictions"/>: <c>users.restricted</c>.</summary>
public sealed class PgUserRestrictions(Db db) : IUserRestrictions
{
    public async Task<bool> IsRestrictedAsync(int userId)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<bool>(
            "SELECT COALESCE((SELECT restricted FROM users WHERE id = @userId), false)",
            new { userId = (long)userId });
    }
}
