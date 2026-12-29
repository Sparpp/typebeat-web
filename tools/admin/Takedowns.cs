using Dapper;
using Npgsql;

namespace Typebeat.Tools.Admin;

/// <summary>
/// <c>unrank-score</c>, <c>unrank-build</c> and <c>rerank-score</c>. What is taken down here is written down
/// (migration 097, <c>score_takedowns</c>), so that no later start of the site ranks it again.
/// </summary>
public static class Takedowns
{
    private const string remember_sql =
        "INSERT INTO score_takedowns (score_id, reason) SELECT id, 'by_hand' FROM scores WHERE id = @scoreId ON CONFLICT DO NOTHING";

    public static async Task<int> UnrankBuildAsync(NpgsqlConnection conn, string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine("usage: unrank-build <version_hash>");
            return 1;
        }

        string versionHash = args[1];

        long? buildId = await conn.ExecuteScalarAsync<long?>("SELECT id FROM builds WHERE version_hash = @versionHash", new { versionHash });

        if (buildId is null)
        {
            error.WriteLine($"error: no build with version_hash '{versionHash}'.");
            return 1;
        }

        await using var tx = await conn.BeginTransactionAsync();

        // Also those that are down with their account now: they would be ranked again together with it.
        await conn.ExecuteAsync(
            """
            INSERT INTO score_takedowns (score_id, reason)
            SELECT s.id, 'by_hand'
            FROM scores s
            WHERE s.build_id = @buildId
              AND (s.ranked OR s.discord_held
                   OR EXISTS (SELECT 1 FROM score_takedowns t WHERE t.score_id = s.id AND t.reason = 'with_account'))
            ON CONFLICT DO NOTHING
            """,
            new { buildId }, tx);

        int affected = await conn.ExecuteAsync(
            "UPDATE scores SET ranked = false, discord_held = false WHERE build_id = @buildId AND (ranked OR discord_held)",
            new { buildId }, tx);

        await tx.CommitAsync();

        output.WriteLine($"unranked {affected} score(s) from build '{versionHash}' (id {buildId}).");
        return 0;
    }

    public static async Task<int> SetRankedAsync(NpgsqlConnection conn, string[] args, bool ranked, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine($"usage: {args[0]} <score_id>");
            return 1;
        }

        if (!long.TryParse(args[1], out long scoreId))
        {
            error.WriteLine($"error: score_id '{args[1]}' is not a valid number.");
            return 1;
        }

        await using var tx = await conn.BeginTransactionAsync();

        bool? before = await conn.ExecuteScalarAsync<bool?>("SELECT ranked FROM scores WHERE id = @scoreId FOR UPDATE", new { scoreId }, tx);

        if (before is not { } wasRanked)
        {
            error.WriteLine($"error: no score with id {scoreId}.");
            return 1;
        }

        int remembered = ranked
            ? await conn.ExecuteAsync("DELETE FROM score_takedowns WHERE score_id = @scoreId", new { scoreId }, tx)
            : await conn.ExecuteAsync(remember_sql, new { scoreId }, tx);

        // A held play (waiting for its player to link a Discord account) is unranked for now; unranking it ends the wait.
        // Whatever goes back is priced again at the next start: it was settled at 0 pp while it was down.
        int changed = await conn.ExecuteAsync(
            """
            UPDATE scores
            SET ranked = @ranked, discord_held = false, pp_version = CASE WHEN @ranked THEN 0 ELSE pp_version END
            WHERE id = @scoreId AND (ranked <> @ranked OR discord_held)
            """,
            new { ranked, scoreId }, tx);

        await tx.CommitAsync();

        string state = ranked.ToString().ToLowerInvariant();

        if (changed > 0)
            output.WriteLine($"score {scoreId}: ranked {wasRanked.ToString().ToLowerInvariant()} -> {state}.");
        else if (remembered > 0 && !ranked)
            output.WriteLine($"score {scoreId} already ranked={state}; it now stays so until rerank-score.");
        else
            output.WriteLine($"score {scoreId} already ranked={state}; no change.");

        return 0;
    }
}
