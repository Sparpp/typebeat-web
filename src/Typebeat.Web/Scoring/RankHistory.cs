using Dapper;
using Npgsql;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Scoring;

/// <summary>
/// Rank history (backlog 520, <c>062_rank_history.sql</c>): a daily record of every player's pp
/// global rank, the same rank <c>statistics.global_rank</c> serves, plus the best rank each player
/// has ever held. Backend only: the client already deserializes both fields off the user payload
/// (<c>APIUser.RankHighest</c>, <c>Statistics.RankHistory</c>), and nothing draws them yet.
///
/// <para>
/// SNAPSHOT: <see cref="SnapshotAsync"/> runs as a step of the hourly housekeeping pass, under its
/// advisory lock, and claims the UTC day in <c>rank_history_days</c> in the same transaction it
/// writes the day's rows in, so the first pass of a day takes the snapshot and every later pass
/// that day is a no-op. The rank is <see cref="PpRanking.PerUserTotalSql"/> ranked by the same
/// <c>dense_rank() OVER (ORDER BY total_pp DESC)</c> <see cref="PpRanking.ForUserAsync"/> uses, so
/// a snapshot is exactly what the profile header would have shown at that instant. A player with
/// no pp-earning play that day gets no row.
/// </para>
///
/// <para>
/// SERVED SHAPE, osu-web's (<c>App\Models\RankHistory::getDataAttribute</c>): <c>{mode, data}</c>
/// with <see cref="WindowDays"/> integers, oldest first. <c>data[i]</c> for <c>i &lt; 89</c> is the
/// snapshot of the UTC day <c>89 - i</c> days before today, and the last entry is the player's LIVE
/// rank rather than today's snapshot (osu-web ignores the current day's slot the same way). The gap
/// rule is osu-web's too: a day with no snapshot of the player (unranked that day, or no pass ran)
/// is 0, and so is the last entry while the player is unranked now. The whole field is null for a
/// player who has never been snapshotted (osu-web's "no history row"), which is exactly a player
/// with no <c>rank_highest</c> row.
/// </para>
///
/// <para>
/// RANK HIGHEST is the lowest snapshotted rank and the instant of the snapshot that FIRST reached
/// it (a later tie keeps the earlier time). Like osu-web it is read from storage, not blended with
/// the live rank, so a rank first reached today appears with the next day's snapshot.
/// </para>
/// </summary>
public static class RankHistory
{
    /// <summary>Entries in the served series, osu-web's 90 (89 past days plus the live rank).</summary>
    public const int WindowDays = 90;

    /// <summary>What one snapshot step did.</summary>
    /// <param name="Taken">False when this UTC day had already been snapshotted, so nothing was written.</param>
    /// <param name="Day">The UTC day the step claimed (or found already claimed).</param>
    /// <param name="Players">Ranked players recorded for the day; 0 when not taken.</param>
    /// <param name="Pruned">Rows deleted for falling outside the window.</param>
    public readonly record struct SnapshotResult(bool Taken, DateOnly Day, int Players, int Pruned);

    /// <summary>
    /// Takes the snapshot for <paramref name="now"/>'s UTC day unless that day already has one.
    /// <paramref name="now"/> is bound as a parameter (never the database's now()), so a test names
    /// the day it means. Updates <c>rank_highest</c> from the new rows and prunes rows the served
    /// window can no longer reach. One transaction: a failure leaves the day unclaimed, so the next
    /// hourly pass retries it.
    /// </summary>
    public static async Task<SnapshotResult> SnapshotAsync(NpgsqlConnection conn, DateTimeOffset now, CancellationToken ct = default)
    {
        var utcNow = now.ToUniversalTime();
        var day = DateOnly.FromDateTime(utcNow.UtcDateTime);
        var parameters = new { day = dayParameter(day), now = utcNow, oldest = dayParameter(day.AddDays(-(WindowDays - 1))) };

        await using var tx = await conn.BeginTransactionAsync(ct);

        int claimed = await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO rank_history_days (day, taken_at, players) VALUES (@day::date, @now, 0) ON CONFLICT (day) DO NOTHING",
            parameters, tx, cancellationToken: ct));

        if (claimed == 0)
        {
            await tx.RollbackAsync(ct);
            return new SnapshotResult(false, day, 0, 0);
        }

        int players = await conn.ExecuteAsync(new CommandDefinition(
            $"""
             INSERT INTO rank_history (user_id, day, rank)
             SELECT totals.user_id, @day::date, (dense_rank() OVER (ORDER BY totals.total_pp DESC))::int
             FROM ({PpRanking.PerUserTotalSql}) totals
             """,
            parameters, tx, cancellationToken: ct));

        // Strictly better only, so a tie keeps the time the rank was first reached.
        await conn.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO rank_highest (user_id, rank, updated_at)
            SELECT user_id, rank, @now FROM rank_history WHERE day = @day::date
            ON CONFLICT (user_id) DO UPDATE SET rank = excluded.rank, updated_at = excluded.updated_at
            WHERE excluded.rank < rank_highest.rank
            """,
            parameters, tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE rank_history_days SET players = @players WHERE day = @day::date",
            new { parameters.day, players }, tx, cancellationToken: ct));

        int pruned = await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM rank_history WHERE day < @oldest::date", parameters, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);

        return new SnapshotResult(true, day, players, pruned);
    }

    /// <summary>
    /// One player's <c>rank_history</c> and <c>rank_highest</c> as of <paramref name="now"/>, both
    /// null for a player never snapshotted. <paramref name="currentRank"/> is the live pp rank the
    /// same payload's statistics carry, so the series always ends on the number printed beside it.
    /// </summary>
    public static async Task<(RankHistoryWire? History, RankHighestWire? Highest)> ForUserAsync(
        NpgsqlConnection conn, long userId, long? currentRank, DateTimeOffset now, CancellationToken ct = default)
    {
        var highest = await conn.QuerySingleOrDefaultAsync<(int Rank, DateTime UpdatedAt)?>(new CommandDefinition(
            "SELECT rank AS Rank, updated_at AS UpdatedAt FROM rank_highest WHERE user_id = @userId",
            new { userId }, cancellationToken: ct));

        if (highest is not { } h)
            return (null, null);

        var today = DateOnly.FromDateTime(now.ToUniversalTime().UtcDateTime);

        var rows = await conn.QueryAsync<(DateOnly Day, int Rank)>(new CommandDefinition(
            "SELECT day AS Day, rank AS Rank FROM rank_history WHERE user_id = @userId AND day >= @oldest::date AND day < @today::date",
            new { userId, oldest = dayParameter(today.AddDays(-(WindowDays - 1))), today = dayParameter(today) },
            cancellationToken: ct));

        var data = Data(rows.Select(r => (today.DayNumber - r.Day.DayNumber, r.Rank)), currentRank);

        var updatedAt = DateTime.SpecifyKind(h.UpdatedAt, DateTimeKind.Utc);
        return (
            new RankHistoryWire { Mode = UserWire.PlayMode, Data = data },
            new RankHighestWire { Rank = h.Rank, UpdatedAt = updatedAt.ToString("o") });
    }

    /// <summary>
    /// The served series from snapshots keyed by how many days before today they were taken.
    /// Entry <c>i</c> is the snapshot <c>WindowDays - 1 - i</c> days ago; a day with no snapshot is 0;
    /// the last entry is <paramref name="currentRank"/> (0 when unranked), never today's snapshot.
    /// Snapshots outside <c>1 .. WindowDays - 1</c> days ago are ignored.
    /// </summary>
    public static int[] Data(IEnumerable<(int DaysAgo, int Rank)> snapshots, long? currentRank)
    {
        var data = new int[WindowDays];

        foreach (var (daysAgo, rank) in snapshots)
        {
            if (daysAgo is >= 1 and < WindowDays)
                data[WindowDays - 1 - daysAgo] = rank;
        }

        data[WindowDays - 1] = currentRank is { } r ? (int)r : 0;
        return data;
    }

    /// <summary>A UTC day as the <c>date</c> parameter Npgsql binds a midnight DateTime to.</summary>
    private static DateTime dayParameter(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
}
