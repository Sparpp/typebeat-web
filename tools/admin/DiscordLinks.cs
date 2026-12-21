using Dapper;
using Npgsql;

/// <summary>
/// The staff side of the Discord links (migration 081): <c>discord-links</c> shows which Discord accounts
/// a type!beat account has linked, and <c>free-discord</c> lets one be linked to another account.
/// </summary>
public static class DiscordLinks
{
    public static async Task<int> ListAsync(NpgsqlConnection conn, string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine("usage: discord-links <username>");
            return 1;
        }

        long? userId = await conn.ExecuteScalarAsync<long?>("SELECT id FROM users WHERE username = @name::citext", new { name = args[1] });

        if (userId is null)
        {
            error.WriteLine($"error: no user named '{args[1]}'.");
            return 1;
        }

        var rows = (await conn.QueryAsync<(string DiscordId, string Username, DateTime LinkedAt, bool Current)>(
            """
            SELECT l.discord_id, l.username, l.linked_at,
                   EXISTS (SELECT 1 FROM user_external_logins e
                           WHERE e.provider = 'discord' AND e.subject = l.discord_id AND e.user_id = l.user_id)
            FROM discord_links l
            WHERE l.user_id = @userId
            ORDER BY l.id
            """,
            new { userId })).ToList();

        if (rows.Count == 0)
        {
            output.WriteLine("no Discord account was ever linked.");
            return 0;
        }

        output.WriteLine($"{"DISCORD_ID",-21} {"USERNAME",-34} {"LINKED",-18} {"CURRENT",-7}");
        foreach (var (discordId, username, linkedAt, current) in rows)
            output.WriteLine($"{discordId,-21} {username,-34} {linkedAt,-18:yyyy-MM-dd HH:mm} {(current ? "yes" : "no"),-7}");

        return 0;
    }

    /// <summary>Forgets every link of one Discord account, the current one included.</summary>
    public static async Task<int> FreeAsync(NpgsqlConnection conn, string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine("usage: free-discord <discord_id>");
            return 1;
        }

        string discordId = args[1];

        await using var tx = await conn.BeginTransactionAsync();

        var names = (await conn.QueryAsync<string>(
            """
            WITH freed AS (DELETE FROM discord_links WHERE discord_id = @discordId RETURNING user_id)
            SELECT u.username::text FROM freed f JOIN users u ON u.id = f.user_id ORDER BY u.id
            """,
            new { discordId }, tx)).ToList();

        await conn.ExecuteAsync("DELETE FROM user_external_logins WHERE provider = 'discord' AND subject = @discordId", new { discordId }, tx);
        await tx.CommitAsync();

        if (names.Count == 0)
        {
            error.WriteLine($"error: Discord account {discordId} is not linked to anyone. 'discord-links <username>' shows the ids.");
            return 1;
        }

        output.WriteLine($"freed Discord account {discordId} from: {string.Join(", ", names)}.");
        return 0;
    }
}
