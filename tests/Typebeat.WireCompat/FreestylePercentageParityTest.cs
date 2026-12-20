using Dapper;
using Npgsql;
using ClientBeatmap = typebeat.Game.Rulesets.TypeBeat.Beatmaps.TypeBeatBeatmap;
using ClientLine = typebeat.Game.Rulesets.TypeBeat.Beatmaps.LyricLine;

namespace Typebeat.WireCompat;

/// <summary>
/// The figure behind the freestyle: search filter, which each side works out on its own: the game from the lines of a map, the site
/// from the lyrics it stores (079_freestyle_percentage.sql). Both must give the same number for the same map.
/// </summary>
[TestFixture]
public class FreestylePercentageParityTest
{
    [TestCase("hello there")]
    [TestCase("&&&&& &&&&&")]
    // One freestyle word to a line, which the site's freestyle_cell_count does not see.
    [TestCase("&&&&&", "&&&")]
    [TestCase("hello ther&", "more word&")]
    [TestCase("&&&&&", "Words, (and) more: 50% o'clock", "half-time &&& 12")]
    public async Task BothSidesMeasureTheSameShare(params string[] lines)
    {
        double game = ClientBeatmap.FreestylePercentageOf(lines.Select(l => new ClientLine { RawText = l, StartTime = 0, EndTime = 1000, SingEndTime = 1000, Units = [] }));

        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();

        // The lyrics as ParsedDifficulty.LyricsText stores them. Rolled back, so no other test sees the row.
        double? site = await conn.ExecuteScalarAsync<double?>(
            "INSERT INTO beatmaps (set_id, checksum_md5, lyrics) VALUES (@set, md5(random()::text), @lyrics) RETURNING freestyle_percentage",
            new { set = ServerFixture.SeededBeatmapSetId, lyrics = string.Join('\n', lines) }, transaction);

        Assert.That(site, Is.EqualTo(game));
    }
}
