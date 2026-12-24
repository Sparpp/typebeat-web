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

        await using (var tx = await conn.BeginTransactionAsync())
        {
            await conn.ExecuteAsync("SELECT set_config('typebeat.reason', @reason, true)", new { reason }, tx);
            await conn.ExecuteAsync("UPDATE users SET restricted = @restricted WHERE id = @userId", new { restricted, userId }, tx);
            await tx.CommitAsync();
        }

        if (restricted)
        {
            int unranked = await conn.ExecuteAsync(
                "UPDATE scores SET ranked = false WHERE user_id = @userId AND ranked",
                new { userId });

            int revoked = await conn.ExecuteAsync(
                "UPDATE oauth_tokens SET revoked_at = now() WHERE user_id = @userId AND revoked_at IS NULL",
                new { userId });

            output.WriteLine($"restricted user '{username}' (id {userId}); unranked {unranked} score(s), revoked {revoked} token(s).");
        }
        else
        {
            output.WriteLine($"unrestricted user '{username}' (id {userId}).");
            output.WriteLine("note: previously-unranked scores are NOT automatically re-ranked.");
        }

        return 0;
    }
}
