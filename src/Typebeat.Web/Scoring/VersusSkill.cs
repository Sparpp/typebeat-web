using Dapper;
using Npgsql;

namespace Typebeat.Web.Scoring;

/// <summary>What a player is dealt Versus cards by.</summary>
/// <param name="Wpm">The WPM on their profile (<see cref="ProfileWpm"/>); 0 with no play to read it from.</param>
/// <param name="Stars">The mean stars of the plays that WPM is the mean of.</param>
/// <param name="Songs">How many plays, one per song, those are; below <see cref="VersusSkills.RequiredSongs"/> the player is not ready.</param>
public sealed record VersusSkill(double Wpm, double Stars, int Songs);

public static class VersusSkills
{
    /// <summary>The fewest songs a player needs behind their WPM to play Versus.</summary>
    public const int RequiredSongs = 5;

    public static async Task<VersusSkill> OfAsync(NpgsqlConnection conn, long userId, CancellationToken ct)
    {
        var plays = await conn.QueryAsync<Row>(new CommandDefinition(ProfileWpm.PlaysSql("sc.user_id = @userId"), new { userId }, cancellationToken: ct));
        var fastest = ProfileWpm.FastestPlays(plays.Select(r => new ProfileWpm.Play(r.Song, r.MapWpm, r.Accuracy, r.ModsJson, r.StarsPlayed)));

        return fastest.Count == 0
            ? new VersusSkill(0, 0, 0)
            : new VersusSkill(fastest.Average(p => p.Pace), fastest.Average(p => p.Play.Stars), fastest.Count);
    }

    private sealed record Row(long UserId, long Song, double? MapWpm, double Accuracy, string? ModsJson, double Stars, double? StarsDoubleTime, double? StarsHalfTime)
    {
        /// <summary>The map's stars at the play's rate; at a rate that has no rating (yet), the map's own.</summary>
        public double StarsPlayed
        {
            get
            {
                double rate = RateMods.EffectiveRate(GateRefund.ParseMods(ModsJson).Select(m => (m.Acronym, m.SpeedChange)));

                return (rate == RateMods.DoubleTimeBaseRate ? StarsDoubleTime : rate == RateMods.HalfTimeBaseRate ? StarsHalfTime : null) ?? Stars;
            }
        }
    }
}
