namespace Typebeat.Web.Scoring;

/// <summary>
/// The WPM on a profile's stats card: what pace this player has shown they can type at, read off
/// their <see cref="Count"/> fastest plays at <see cref="AccuracyFloor"/> or better.
///
/// <para>
/// WHICH PACE OF A MAP. Neither of the two obvious ones says what a play proves. A map's AVERAGE
/// (<c>beatmaps.wpm</c>) understates a bursty map: a song that idles through its verses and then
/// races through its chorus averages slow, yet clearing it took the chorus's speed. Its PEAK
/// (<c>beatmaps.peak_wpm</c>, a 30-cell window) overstates every map: a few seconds of burst is a
/// speed a player can reach without being able to hold it. The figure in between already exists:
/// the map's TARGET pace (<c>beatmaps.target_wpm</c>, LyricPace's hardest 30-second window), the
/// speed the map asks to be SUSTAINED, which is a capability rather than a moment. A map whose
/// target has not been computed yet falls back to its average.
/// </para>
///
/// <para>
/// WHAT A PLAY PROVES OF THAT PACE. A play at a rate mod typed the map at that rate, so the pace
/// scales with it (read as the play-time gate reads a stack, <see cref="RateMods.EffectiveRate"/>:
/// the slowest rate in it, the reading that concedes the least). And a play that hit 85% of a pace
/// did not type that pace: it is weighted by its accuracy, the convention typing tests use for an
/// adjusted WPM.
/// </para>
///
/// <para>
/// WHICH PLAYS. The fastest, not the best-pp ones: pp rewards a map's difficulty as a whole, so the
/// Best list holds slow, hard maps that say little about pace. A play under <see cref="AccuracyFloor"/>
/// does not count at all, or a run that raced a fast map and missed a third of it would lead the
/// figure. Each song counts once, as it does for pp (<see cref="PpRanking.SongOf"/>): its fastest
/// qualifying play on any of its mapsets, so a player cannot raise the figure by playing one fast song ten times.
/// </para>
///
/// <para>
/// THE FIGURE is the plain mean of those plays, so one outlier among ten moves it a tenth of its
/// distance. A player with fewer qualifying songs averages what they have; one with none shows no
/// figure.
/// </para>
/// </summary>
public static class ProfileWpm
{
    /// <summary>How many of the player's fastest songs the figure averages.</summary>
    public const int Count = 10;

    /// <summary>The least accuracy a play needs to count toward the figure.</summary>
    public const double AccuracyFloor = 0.70;

    /// <summary>One of the player's plays, as the figure reads it.</summary>
    /// <param name="Song">The song the play's map is of (<see cref="PpRanking.SongOf"/>), so that it counts once.</param>
    /// <param name="MapWpm">The map's target pace, else its average; null when the map has neither.</param>
    /// <param name="Accuracy">The play's accuracy, 0 to 1.</param>
    /// <param name="ModsJson">The play's stored mods.</param>
    /// <param name="Stars">The map's stars at the play's rate; the figure does not read them (<see cref="VersusSkills"/> does).</param>
    public readonly record struct Play(long Song, double? MapWpm, double Accuracy, string? ModsJson, double Stars = 0);

    /// <summary>The pace one play proves: the map's pace at the play's rate, weighted by its accuracy.</summary>
    public static double? Of(Play play)
    {
        if (play.MapWpm is not double wpm || !double.IsFinite(wpm) || wpm <= 0)
            return null;

        double rate = RateMods.EffectiveRate(GateRefund.ParseMods(play.ModsJson).Select(m => (m.Acronym, m.SpeedChange)));

        return wpm * rate * Math.Clamp(play.Accuracy, 0, 1);
    }

    /// <summary>
    /// The mean pace of the <see cref="Count"/> fastest songs, each read off its fastest play at
    /// <see cref="AccuracyFloor"/> or better; null when no play qualifies.
    /// </summary>
    public static double? Average(IEnumerable<Play> plays)
    {
        var paces = Fastest(plays);
        return paces.Count > 0 ? paces.Average() : null;
    }

    /// <summary>The paces <see cref="Average"/> is the mean of, fastest first; empty when no play qualifies.</summary>
    public static IReadOnlyList<double> Fastest(IEnumerable<Play> plays) => FastestPlays(plays).Select(p => p.Pace).ToList();

    /// <summary>The plays <see cref="Fastest"/> reads its paces off, each with its pace.</summary>
    public static IReadOnlyList<(Play Play, double Pace)> FastestPlays(IEnumerable<Play> plays)
        => plays.Where(p => p.Accuracy >= AccuracyFloor)
                .Select(p => (Play: p, Pace: Of(p)))
                .Where(p => p.Pace != null)
                .GroupBy(p => p.Play.Song, p => (p.Play, Pace: p.Pace!.Value))
                .Select(song => song.MaxBy(p => p.Pace))
                .OrderByDescending(p => p.Pace)
                .Take(Count)
                .ToList();

    /// <summary>
    /// The plays the figure chooses from: the player's most accurate ranked play of each map under each
    /// mod stack (loved sets and difficulties taken out of their set excluded), each with its map's
    /// target pace (its average while the backfill has not reached it). Not the best score alone: a better
    /// score at a slower rate, or under the accuracy floor, would hide the faster play. Every map is
    /// returned: picking the fastest needs the rate a play's mods carry, which is read in C#. Columns are
    /// <c>UserId</c>, then <see cref="Play"/>'s with the map's own stars, then its stars at the two rated rates.
    /// </summary>
    /// <param name="players">Which players', as a condition on <c>sc.user_id</c>.</param>
    public static string PlaysSql(string players)
        => $"""
            SELECT best.user_id AS UserId, {PpRanking.SongOf("s")} AS Song, coalesce(b.target_wpm, b.wpm) AS MapWpm, best.accuracy AS Accuracy, best.mods AS ModsJson,
                   b.difficulty_rating AS Stars, b.sr_dt AS StarsDoubleTime, b.sr_ht AS StarsHalfTime
            FROM (
                SELECT sc.user_id, sc.beatmap_id, max(sc.accuracy) AS accuracy, sc.mods
                FROM scores sc
                WHERE {players} AND {BeatmapLeaderboard.PlayQualifies("sc", "true")}
                GROUP BY sc.user_id, sc.beatmap_id, sc.mods
            ) best
            JOIN beatmaps b ON b.id = best.beatmap_id
            JOIN beatmapsets s ON s.id = b.set_id
            WHERE {ProfileScores.OnVisibleSet("s")} AND s.status <> 'loved' AND {BeatmapLeaderboard.Live("b")}
            """;
}
