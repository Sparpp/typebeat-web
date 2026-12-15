using Dapper;
using Npgsql;

namespace Typebeat.Tools.Admin;

/// <summary>
/// recommend-set, unrecommend-set and list-recommended: the owner's recommended maps
/// (recommended_beatmapsets, migration 073), which GET /api/v2/beatmapsets/recommended serves to the
/// game's first-run setup in position order. Positions are kept 1..n with no gaps.
///
/// <para>Its own file, and writers passed in, so the tests drive the commands themselves against a
/// test database.</para>
/// </summary>
public static class RecommendedSets
{
    /// <summary>The endpoint's order, tie breaks included.</summary>
    private const string order_by = "ORDER BY r.position, r.added_at, r.set_id";

    /// <summary>
    /// Whether the endpoint serves a set (aliased <c>s</c>, its owner <c>u</c>). A copy of
    /// <c>RecommendedBeatmapsetEndpoints.ListedSql</c> in src/Typebeat.Web, since this tool does not
    /// reference the site; <c>RecommendedMapsTest</c> holds the two to the same answer.
    /// </summary>
    private const string listed_sql =
        """
        s.status IN ('pending', 'wip', 'unranked', 'ranked', 'loved') AND NOT u.restricted
        AND (SELECT v.package_key FROM set_versions v WHERE v.set_id = s.id ORDER BY v.version_no DESC LIMIT 1) IS NOT NULL
        """;

    public sealed record Entry(int Position, long SetId, string Status, bool Listed, string Artist, string Title);

    /// <summary>The list in the endpoint's order, every entry, listed or not.</summary>
    public static async Task<List<Entry>> LoadAsync(NpgsqlConnection conn)
        => (await conn.QueryAsync<Entry>(
            $"""
             SELECT r.position AS position, r.set_id AS setId, s.status AS status, ({listed_sql}) AS listed,
                    s.artist AS artist, s.title AS title
             FROM recommended_beatmapsets r
             JOIN beatmapsets s ON s.id = r.set_id
             JOIN users u ON u.id = s.owner_id
             {order_by}
             """)).ToList();

    /// <summary>recommend-set &lt;set_id&gt; [position]: adds a set at the end, or at a position (moving it if listed already).</summary>
    public static async Task<int> RecommendAsync(NpgsqlConnection conn, string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine("usage: recommend-set <set_id> [position]");
            return 1;
        }

        if (!long.TryParse(args[1], out long setId))
        {
            error.WriteLine($"error: set_id '{args[1]}' is not a valid number.");
            return 1;
        }

        int? position = null;

        if (args.Length >= 3)
        {
            if (!int.TryParse(args[2], out int parsed) || parsed < 1)
            {
                error.WriteLine($"error: position '{args[2]}' must be a whole number from 1.");
                return 1;
            }

            position = parsed;
        }

        var set = await conn.QuerySingleOrDefaultAsync<(string Artist, string Title)?>(
            "SELECT artist AS Artist, title AS Title FROM beatmapsets WHERE id = @setId", new { setId });

        if (set is not { } found)
        {
            error.WriteLine($"error: no beatmapset with id {setId}.");
            return 1;
        }

        await using var tx = await conn.BeginTransactionAsync();
        var order = await lockOrderAsync(conn, tx);

        int current = order.IndexOf(setId);

        if (current >= 0 && (position is null || Math.Min(position.Value, order.Count) == current + 1))
        {
            output.WriteLine($"set {setId} is already recommended at position {current + 1}; no change.");
            return 0;
        }

        if (current >= 0)
            order.RemoveAt(current);
        else
            await conn.ExecuteAsync("INSERT INTO recommended_beatmapsets (set_id, position) VALUES (@setId, 0)", new { setId }, tx);

        int index = position is { } p ? Math.Min(p, order.Count + 1) - 1 : order.Count;
        order.Insert(index, setId);

        await writeOrderAsync(conn, tx, order);
        await tx.CommitAsync();

        string name = $"{found.Artist} - {found.Title}";
        output.WriteLine(current >= 0
            ? $"moved set {setId} ({name}) from position {current + 1} to {index + 1} of {order.Count}."
            : $"recommended set {setId} ({name}) at position {index + 1} of {order.Count}.");

        if (!(await LoadAsync(conn)).Single(e => e.SetId == setId).Listed)
            output.WriteLine("note: it is not listed right now; see list-recommended.");

        return 0;
    }

    /// <summary>unrecommend-set &lt;set_id&gt;: takes a set off the list and closes the gap.</summary>
    public static async Task<int> UnrecommendAsync(NpgsqlConnection conn, string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine("usage: unrecommend-set <set_id>");
            return 1;
        }

        if (!long.TryParse(args[1], out long setId))
        {
            error.WriteLine($"error: set_id '{args[1]}' is not a valid number.");
            return 1;
        }

        await using var tx = await conn.BeginTransactionAsync();
        var order = await lockOrderAsync(conn, tx);

        int current = order.IndexOf(setId);

        if (current < 0)
        {
            output.WriteLine($"set {setId} is not recommended; no change.");
            return 0;
        }

        order.RemoveAt(current);
        await conn.ExecuteAsync("DELETE FROM recommended_beatmapsets WHERE set_id = @setId", new { setId }, tx);
        await writeOrderAsync(conn, tx, order);
        await tx.CommitAsync();

        output.WriteLine($"unrecommended set {setId} (was at position {current + 1}); {order.Count} left.");
        return 0;
    }

    /// <summary>list-recommended: every entry in order, with whether the endpoint serves it.</summary>
    public static async Task<int> ListAsync(NpgsqlConnection conn, TextWriter output)
    {
        var entries = await LoadAsync(conn);

        if (entries.Count == 0)
        {
            output.WriteLine("no recommended sets.");
            return 0;
        }

        output.WriteLine($"{"POS",-4} {"SET_ID",-8} {"STATUS",-9} {"LISTED",-7} TITLE");
        foreach (var e in entries)
            output.WriteLine($"{e.Position,-4} {e.SetId,-8} {e.Status,-9} {(e.Listed ? "yes" : "no"),-7} {e.Artist} - {e.Title}");

        return 0;
    }

    /// <summary>
    /// Takes the list's write lock for the transaction (two admins at once queue rather than
    /// interleave; readers are not blocked) and returns the set ids in order.
    /// </summary>
    private static async Task<List<long>> lockOrderAsync(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        await conn.ExecuteAsync("LOCK TABLE recommended_beatmapsets IN SHARE ROW EXCLUSIVE MODE", transaction: tx);

        return (await conn.QueryAsync<long>($"SELECT r.set_id FROM recommended_beatmapsets r {order_by}", transaction: tx)).ToList();
    }

    /// <summary>Numbers <paramref name="order"/> 1..n.</summary>
    private static Task writeOrderAsync(NpgsqlConnection conn, NpgsqlTransaction tx, List<long> order)
        => conn.ExecuteAsync(
            """
            UPDATE recommended_beatmapsets r SET position = o.position::int
            FROM unnest(@ids) WITH ORDINALITY AS o(set_id, position)
            WHERE r.set_id = o.set_id AND r.position <> o.position
            """,
            new { ids = order.ToArray() }, tx);
}
