using Dapper;
using Typebeat.Web.Data;

namespace Typebeat.Web.Auth;

/// <summary>
/// Signs every game install out, once ever: at the first start with the Discord requirement on
/// (<see cref="DiscordRequirement"/>), before the site answers anything. Signing in again is where the
/// game asks for a linked account. <c>game_sign_out</c> (087) keeps that it was done.
///
/// <para>A token does not say what minted it, so its lifetime decides: the game's last
/// <see cref="TokenService.ACCESS_LIFETIME_SECONDS"/>, as does a website session without "Remember me",
/// which ends with them. A remembered website session outlives that and is left alone. A token of the
/// game on /play has no refresh token to its name, but the session it came from.</para>
/// </summary>
public static class GameSignOut
{
    /// <summary>How many sessions were ended, or null when there was nothing to do.</summary>
    public static async Task<int?> RunOnceAsync(Db db, DiscordRequirement discord, ILogger logger, CancellationToken ct = default)
    {
        if (!discord.Required)
            return null;

        await using var conn = await db.OpenAsync(ct);
        await using var transaction = await conn.BeginTransactionAsync(ct);

        if (await conn.ExecuteAsync("INSERT INTO game_sign_out DEFAULT VALUES ON CONFLICT DO NOTHING", transaction: transaction) == 0)
            return null;

        int ended = await conn.ExecuteAsync(
            """
            UPDATE oauth_tokens
            SET revoked_at = now()
            WHERE revoked_at IS NULL
              AND (refresh_expires_at > now() OR (session_id IS NOT NULL AND access_expires_at > now()))
              AND access_expires_at <= created_at + make_interval(secs => @lifetime) + interval '1 hour'
            """,
            new { lifetime = (double)TokenService.ACCESS_LIFETIME_SECONDS }, transaction);

        await transaction.CommitAsync(ct);
        logger.LogInformation("Discord requirement: signed every game out, {Count} session(s) ended", ended);
        return ended;
    }
}
