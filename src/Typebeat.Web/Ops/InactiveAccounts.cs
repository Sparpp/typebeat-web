using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Pages.Settings;
using Typebeat.Web.Scoring;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Ops;

/// <summary>
/// Deletes accounts nobody plays on: no linked Discord or Google account, under <see cref="MIN_PP"/> pp in total,
/// and neither made nor played on in the last <see cref="DAYS"/> days. Run by the first housekeeping pass
/// of each UTC day.
///
/// <para>
/// Only while accounts need a linked Discord account (<see cref="DiscordRequirement"/>), and not in its
/// first <see cref="DAYS"/> days, so nobody is deleted before they have had that long to link one. Turning
/// the requirement off and on again starts the wait over.
/// </para>
///
/// <para>
/// Never deleted: staff, restricted accounts (the restriction and its evidence stay), accounts exempted by
/// hand from linking, and mappers, meaning the owner of any published map and whoever has accepted a
/// difficulty of one.
/// </para>
///
/// <para>
/// This is the deletion a player can ask for in Settings (<see cref="SettingsQueries.AnonymizeAsync"/>): the
/// row is kept without its personal data, along with the scores. The landing page's player count counts
/// rows, so it does not go down.
/// </para>
/// </summary>
public static class InactiveAccounts
{
    public const double MIN_PP = 20;
    public const int DAYS = 30;

    /// <summary>What a pass did. <paramref name="Matching"/> is how many accounts met every condition.</summary>
    public readonly record struct Result(bool Ran, int Matching, IReadOnlyList<long> Deleted)
    {
        public static readonly Result NotRun = new(false, 0, []);
    }

    /// <summary>Everything but the pp total, on a <c>users</c> row aliased <c>u</c>.</summary>
    private static readonly string inactive_sql =
        $"""
         u.deleted_at IS NULL AND NOT u.restricted AND NOT u.is_admin AND NOT u.map_reviewer
         AND u.created_at < @cutoff
         AND NOT {DiscordRequirement.SATISFIED_SQL}
         AND NOT EXISTS (SELECT 1 FROM scores s WHERE s.user_id = u.id AND s.ended_at >= @cutoff)
         AND NOT EXISTS (SELECT 1 FROM beatmapsets m WHERE m.owner_id = u.id AND m.status IN {BeatmapsetEndpoints.PublishedSql})
         AND NOT EXISTS (SELECT 1 FROM beatmap_collaborators c JOIN beatmaps b ON b.id = c.beatmap_id JOIN beatmapsets m ON m.id = b.set_id
                         WHERE c.user_id = u.id AND c.accepted_at IS NOT NULL AND c.ended_at IS NULL AND m.status IN {BeatmapsetEndpoints.PublishedSql})
         -- A play waiting for its price (Packages/PpBackfill.cs) leaves the pp total too low to judge by.
         AND NOT EXISTS (SELECT 1 FROM scores s WHERE s.user_id = u.id AND s.ranked AND s.pp_version < @ppVersion)
         """;

    public static async Task<Result> SweepAsync(
        Db db, IFileStore store, DiscordRequirement requirement, DateTimeOffset now, ILogger logger, CancellationToken ct = default)
    {
        var utcNow = now.ToUniversalTime();
        await using var conn = await db.OpenAsync(ct);

        if (!requirement.Required)
        {
            await conn.ExecuteAsync("DELETE FROM discord_requirement_state");
            return Result.NotRun;
        }

        await conn.ExecuteAsync(
            "INSERT INTO discord_requirement_state (since) VALUES (@utcNow) ON CONFLICT (id) DO NOTHING", new { utcNow });

        // Claimed before the work, so a day is swept once even by two app instances (a deploy overlap).
        // Whatever a failed pass left is tomorrow's.
        var since = await conn.ExecuteScalarAsync<DateTime?>(
            """
            UPDATE discord_requirement_state SET swept_day = @day::date
            WHERE swept_day IS DISTINCT FROM @day::date
            RETURNING since
            """,
            new { day = utcNow.UtcDateTime.Date });

        if (since is null)
            return Result.NotRun;

        var parameters = new { cutoff = utcNow.AddDays(-DAYS), minPp = MIN_PP, ppVersion = PerformancePoints.VERSION };

        var matching = (await conn.QueryAsync<long>(
            $"""
             SELECT u.id
             FROM users u
             LEFT JOIN ({PpRanking.PerUserTotalSql}) t ON t.user_id = u.id
             WHERE {inactive_sql} AND COALESCE(t.total_pp, 0) < @minPp
             ORDER BY u.id
             """,
            parameters)).ToList();

        if (since > parameters.cutoff)
        {
            logger.LogInformation("Inactive accounts: {Count} match, none deleted before {Start:yyyy-MM-dd}.", matching.Count, since.Value.AddDays(DAYS));
            return new Result(true, matching.Count, []);
        }

        var deleted = new List<long>();

        foreach (long id in matching)
        {
            ct.ThrowIfCancellationRequested();

            if (await deleteAsync(conn, store, id, parameters, ct))
                deleted.Add(id);
        }

        logger.LogInformation("Inactive accounts: deleted {Count}.", deleted.Count);
        return new Result(true, matching.Count, deleted);
    }

    /// <summary>
    /// Deletes one account if it is still inactive. The row is locked first and the conditions read after,
    /// so a Discord link or a score that landed since the list was made keeps the account, and one that is
    /// on its way waits for the answer (both take a key lock on the row).
    /// </summary>
    private static async Task<bool> deleteAsync(NpgsqlConnection conn, IFileStore store, long id, object parameters, CancellationToken ct)
    {
        (string? AvatarKey, string? CoverKey) media;

        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await conn.ExecuteAsync("SELECT 1 FROM users WHERE id = @id FOR UPDATE", new { id }, tx);

            var recheck = new DynamicParameters(parameters);
            recheck.Add("id", id);

            if (!await conn.ExecuteScalarAsync<bool>($"SELECT EXISTS (SELECT 1 FROM users u WHERE u.id = @id AND {inactive_sql})", recheck, tx))
                return false;

            media = await SettingsQueries.MediaKeysAsync(conn, id);
            await SettingsQueries.AnonymizeAsync(conn, id, tx);
            await tx.CommitAsync(ct);
        }

        foreach (string? key in new[] { media.AvatarKey, media.CoverKey })
        {
            try
            {
                if (key is not null)
                    await store.DeleteObjectAsync(key, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The account is already deleted; a picture left behind is only wasted space.
            }
        }

        return true;
    }
}
