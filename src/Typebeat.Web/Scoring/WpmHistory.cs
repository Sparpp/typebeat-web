using Dapper;
using Npgsql;

namespace Typebeat.Web.Scoring;

/// <summary>
/// WPM history (<c>089_wpm_history.sql</c>): a daily record of the WPM every player's profile shows
/// (<see cref="ProfileWpm"/>). Kept for later use, nothing reads it yet.
///
/// <para>
/// Taken as <see cref="RankHistory"/> is, by the first housekeeping pass of each UTC day. Only a figure
/// that differs from the player's last one is written, so a player's WPM on a day is that of their last
/// row on or before it. A restricted or deleted account is passed over: its rows stay as they were.
/// </para>
/// </summary>
public static class WpmHistory
{
    /// <summary>What one snapshot step did.</summary>
    /// <param name="Taken">False when this UTC day had already been snapshotted, so nothing was written.</param>
    /// <param name="Day">The UTC day the step claimed (or found already claimed).</param>
    /// <param name="Players">Players with a figure that day; 0 when not taken.</param>
    /// <param name="Changed">Rows written: the players whose figure is not what it last was.</param>
    public readonly record struct SnapshotResult(bool Taken, DateOnly Day, int Players, int Changed);

    /// <summary>
    /// Takes the snapshot for <paramref name="now"/>'s UTC day unless that day already has one. One
    /// transaction: a failure leaves the day unclaimed, so the next hourly pass retries it.
    /// </summary>
    public static async Task<SnapshotResult> SnapshotAsync(NpgsqlConnection conn, DateTimeOffset now, CancellationToken ct = default)
    {
        var utcNow = now.ToUniversalTime();
        var day = DateOnly.FromDateTime(utcNow.UtcDateTime);
        var dayParameter = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        await using var tx = await conn.BeginTransactionAsync(ct);

        int claimed = await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO wpm_history_days (day, taken_at, players) VALUES (@day::date, @now, 0) ON CONFLICT (day) DO NOTHING",
            new { day = dayParameter, now = utcNow }, tx, cancellationToken: ct));

        if (claimed == 0)
        {
            await tx.RollbackAsync(ct);
            return new SnapshotResult(false, day, 0, 0);
        }

        const string listed = "SELECT u.id FROM users u WHERE NOT u.restricted AND u.deleted_at IS NULL";

        var plays = await conn.QueryAsync<(long UserId, long SetId, double? MapWpm, double Accuracy, string? ModsJson)>(new CommandDefinition(
            ProfileWpm.PlaysSql($"sc.user_id IN ({listed})"), transaction: tx, cancellationToken: ct));

        var current = new Dictionary<long, (double? Wpm, int Songs)>();

        foreach (var player in plays.GroupBy(p => p.UserId, p => new ProfileWpm.Play(p.SetId, p.MapWpm, p.Accuracy, p.ModsJson)))
        {
            var fastest = ProfileWpm.Fastest(player);

            // Rounded, so the order the plays are read in never makes a change out of the last bits of a mean.
            if (fastest.Count > 0 && Math.Round(fastest.Average(), 2) is > 0 and var wpm)
                current[player.Key] = (wpm, fastest.Count);
        }

        var last = (await conn.QueryAsync<(long UserId, double? Wpm, int Songs)>(new CommandDefinition(
            $"""
             SELECT DISTINCT ON (h.user_id) h.user_id AS UserId, h.wpm AS Wpm, h.songs::int AS Songs
             FROM wpm_history h
             WHERE h.user_id IN ({listed}) AND h.day < @day::date
             ORDER BY h.user_id, h.day DESC
             """,
            new { day = dayParameter }, tx, cancellationToken: ct))).ToDictionary(r => r.UserId, r => (r.Wpm, r.Songs));

        // Whoever has a figure now, and whoever had one.
        var changed = current.Keys.Union(last.Keys)
                             .Select(id => (Id: id, Figure: current.GetValueOrDefault(id)))
                             .Where(p => !last.TryGetValue(p.Id, out var before) || before != p.Figure)
                             .ToList();

        await conn.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO wpm_history (user_id, day, wpm, songs)
            SELECT r.user_id, @day::date, r.wpm, r.songs
            FROM unnest(@ids::bigint[], @wpms::double precision[], @songs::int[]) AS r (user_id, wpm, songs)
            """,
            new
            {
                day = dayParameter,
                ids = changed.Select(p => p.Id).ToArray(),
                wpms = changed.Select(p => p.Figure.Wpm).ToArray(),
                songs = changed.Select(p => p.Figure.Songs).ToArray(),
            },
            tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE wpm_history_days SET players = @players WHERE day = @day::date",
            new { day = dayParameter, players = current.Count }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);

        return new SnapshotResult(true, day, current.Count, changed.Count);
    }
}
