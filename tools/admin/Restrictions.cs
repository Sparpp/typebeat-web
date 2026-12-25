using Dapper;
using Npgsql;

namespace Typebeat.Tools.Admin;

/// <summary>
/// <c>restrict-user</c> and <c>unrestrict-user</c>. The database records each change by itself
/// (migration 090, <c>restriction_history</c>); the optional reason goes there with it.
/// </summary>
public static class Restrictions
{
    public static async Task<int> SetAsync(NpgsqlConnection conn, string[] args, bool restricted, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine($"usage: {args[0]} <username> [reason]");
            return 1;
        }

        string username = args[1];
        string reason = string.Join(' ', args.Skip(2)).Trim();

        // The cast: a parameter arrives as text, and citext compared with text minds the case.
        long? userId = await conn.ExecuteScalarAsync<long?>("SELECT id FROM users WHERE username = @username::citext", new { username });

        if (userId is null)
        {
            error.WriteLine($"error: no user with username '{username}'.");
            return 1;
        }

        await using var tx = await conn.BeginTransactionAsync();

        // The plays that went down with the account and have no other reason to stay down.
        int comingBack = restricted
            ? 0
            : await conn.ExecuteScalarAsync<int>(
                """
                SELECT count(*)
                FROM scores s
                WHERE s.user_id = @userId AND NOT s.ranked
                  AND EXISTS (SELECT 1 FROM score_takedowns t WHERE t.score_id = s.id AND t.reason = 'with_account')
                  AND NOT EXISTS (SELECT 1 FROM score_takedowns t WHERE t.score_id = s.id AND t.reason <> 'with_account')
                """,
                new { userId }, tx);

        // Restricting: the database writes down which plays were ranked (migration 097) before they are unranked below. Lifting: it ranks them again.
        await conn.ExecuteAsync("SELECT set_config('typebeat.reason', @reason, true)", new { reason }, tx);
        await conn.ExecuteAsync("UPDATE users SET restricted = @restricted WHERE id = @userId", new { restricted, userId }, tx);

        if (restricted)
        {
            int unranked = await conn.ExecuteAsync(
                "UPDATE scores SET ranked = false WHERE user_id = @userId AND ranked",
                new { userId }, tx);

            int revoked = await conn.ExecuteAsync(
                "UPDATE oauth_tokens SET revoked_at = now() WHERE user_id = @userId AND revoked_at IS NULL",
                new { userId }, tx);

            await tx.CommitAsync();
            output.WriteLine($"restricted user '{username}' (id {userId}); unranked {unranked} score(s), revoked {revoked} token(s).");
        }
        else
        {
            await tx.CommitAsync();
            output.WriteLine($"unrestricted user '{username}' (id {userId}); ranked {comingBack} score(s) again.");
        }

        return 0;
    }
}
