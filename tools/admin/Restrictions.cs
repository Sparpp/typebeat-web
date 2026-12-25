using Dapper;
using Npgsql;

namespace Typebeat.Tools.Admin;

/// <summary>
/// <c>restrict-user</c> and <c>unrestrict-user</c>. The database records each change by itself
/// (migration 090, <c>restriction_history</c>); the optional reason goes there with it.
/// The search text of the maps the user has a difficulty of follows the flag.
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

        const string collaborated =
            """
            SELECT b.set_id FROM beatmap_collaborators c JOIN beatmaps b ON b.id = c.beatmap_id
            WHERE c.user_id = @userId
            """;

        // Locked before the rebuild reads them, as in the site's Collaborators.
        await conn.ExecuteAsync(
            $"SELECT 1 FROM beatmapsets WHERE id IN ({collaborated}) ORDER BY id FOR NO KEY UPDATE", new { userId }, tx);

        // Restricting: the database writes down which plays were ranked (migration 097) before they are unranked below. Lifting: it ranks them again.
        await conn.ExecuteAsync("SELECT set_config('typebeat.reason', @reason, true)", new { reason }, tx);
        await conn.ExecuteAsync("UPDATE users SET restricted = @restricted WHERE id = @userId", new { restricted, userId }, tx);

        // Maps are not found by the name of a restricted collaborator.
        await conn.ExecuteAsync(
            $"UPDATE beatmapsets s SET search = beatmapset_search_vector(s.id) WHERE s.id IN ({collaborated})", new { userId }, tx);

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
