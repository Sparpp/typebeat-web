using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;

namespace Typebeat.Web.Tests;

/// <summary>
/// Issues a test player's bearer the way <see cref="TokenService"/> does, after marking the account's email
/// verified: a signed-in game player must be verified before the API serves them, and most tests seed accounts
/// without one. Tests about the unverified path use <see cref="TokenService"/> directly.
/// </summary>
internal sealed class TestTokens(Db db)
{
    private readonly TokenService tokens = new TokenService(db);

    public async Task<TokenPair> IssueAsync(long userId, long accessLifetimeSeconds = TokenService.ACCESS_LIFETIME_SECONDS, bool webSession = false)
    {
        await using (var conn = await db.OpenAsync())
            await conn.ExecuteAsync("UPDATE users SET verified_at = coalesce(verified_at, now()) WHERE id = @userId", new { userId });

        return await tokens.IssueAsync(userId, accessLifetimeSeconds, webSession);
    }
}
