using Dapper;
using Npgsql;

namespace Typebeat.Web.Scoring;

/// <summary>One map in a Versus deck.</summary>
/// <param name="Song">The song the map is of (<see cref="PpRanking.SongOf"/>).</param>
/// <param name="Wpm">The map's target pace, else its average, as <see cref="ProfileWpm"/> reads it.</param>
public sealed record VersusCard(long BeatmapId, string Checksum, long Song, double Wpm, double Stars);

/// <summary>
/// Deals the cards of a Versus match: ranked maps no harder than its weakest player can take, most of them
/// near that player's own WPM.
/// </summary>
public static class VersusDeck
{
    /// <summary>The most cards a deck has.</summary>
    public const int Size = 50;

    /// <summary>The fewest songs a deck is dealt from.</summary>
    public const int Min = 15;

    /// <summary>How far above the lowest WPM, and the lowest stars, a card may be.</summary>
    public const double Limit = 1.1;

    /// <summary>The spread of the cards' WPM around the lowest one, as a share of it.</summary>
    private const double spread = 0.1;

    /// <summary>The deck, shuffled; empty when fewer than <see cref="Min"/> songs suit every player.</summary>
    /// <param name="languages">The languages every player ticked (<see cref="Packages.BeatmapLanguages"/>).</param>
    public static async Task<IReadOnlyList<VersusCard>> DealAsync(NpgsqlConnection conn, IReadOnlyCollection<VersusSkill> players,
                                                                  IReadOnlyCollection<string> languages, Random random, CancellationToken ct)
    {
        double lowest = players.Min(p => p.Wpm);

        // Ordered, so that a seed always deals the same deck.
        var pool = (await conn.QueryAsync<VersusCard>(new CommandDefinition(
            $"""
             SELECT b.id AS BeatmapId, b.checksum_md5::text AS Checksum, {PpRanking.SongOf("s")} AS Song, coalesce(b.target_wpm, b.wpm) AS Wpm, b.difficulty_rating AS Stars
             FROM beatmaps b
             JOIN beatmapsets s ON s.id = b.set_id
             WHERE s.status = 'ranked' AND {BeatmapLeaderboard.Live("b")}
               AND coalesce(b.hit_length_s, b.drain_length_s) BETWEEN 60 AND 300
               AND s.languages <> '{"{}"}' AND s.languages <@ @languages AND NOT s.languages @> ARRAY['instrumental']
               AND coalesce(b.target_wpm, b.wpm) <= @wpm AND b.difficulty_rating <= @stars
             ORDER BY b.id
             """,
            new { languages = languages.ToArray(), wpm = lowest * Limit, stars = players.Min(p => p.Stars) * Limit },
            cancellationToken: ct))).ToList();

        if (pool.DistinctBy(c => c.Song).Count() < Min)
            return [];

        var deck = new List<VersusCard>();

        while (deck.Count < Size && pool.Count > 0)
        {
            double wpm;

            // A normal distribution (Box-Muller) around the lowest WPM, cut off at the limit.
            do
                wpm = lowest * (1 + spread * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
            while (wpm > lowest * Limit);

            var card = pool.MinBy(c => Math.Abs(c.Wpm - wpm))!;
            deck.Add(card);
            pool.RemoveAll(c => c.Song == card.Song);
        }

        // A small pool's nearest songs are picked first, and would all be in the opening hands.
        var shuffled = deck.ToArray();
        random.Shuffle(shuffled);
        return shuffled;
    }
}
