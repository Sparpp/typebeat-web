using System.Net.Http.Headers;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Npgsql;
using typebeat.Game.Beatmaps;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests.Responses;
using typebeat.Game.Online.Rooms;
using typebeat.Game.Replays;
using typebeat.Game.Rulesets.Mods;
using typebeat.Game.Rulesets.Scoring;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;
using typebeat.Game.Rulesets.TypeBeat.Mods;
using typebeat.Game.Rulesets.TypeBeat.Objects;
using typebeat.Game.Rulesets.TypeBeat.Replays;
using typebeat.Game.Rulesets.TypeBeat.Scoring;
using typebeat.Game.Scoring;
using Typebeat.Tools.ScoreRecalc;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Scoring;
using ClientLine = typebeat.Game.Rulesets.TypeBeat.Beatmaps.LyricLine;

namespace Typebeat.WireCompat;

/// <summary>
/// tools/score-recalc knows every rule the site stores a play by: a play that was just submitted to the site, or
/// marked by it, comes out of a dry run of either sweep exactly as it is stored.
/// </summary>
[TestFixture]
public class ScoreRecalcFreshPlaysTest
{
    /// <summary>What was played, on what, and what the site did with it since.</summary>
    /// <param name="Mods">A new instance for each use.</param>
    /// <param name="Status">Of the set, when it is played.</param>
    /// <param name="Measured">Whether the played length of the map is stored.</param>
    /// <param name="Since">SQL on the stored score @id and its set @setId.</param>
    public sealed record Play(string Name, Func<Mod[]> Mods, bool Japanese = false, string Status = "ranked", bool Measured = true, bool Marked = false, string? Since = null)
    {
        public override string ToString() => Name;
    }

    private const string hold = "UPDATE scores SET ranked = false, discord_held = true WHERE id = @id";

    private static readonly Play[] plays =
    [
        new("no mods", () => []),
        new("Double Time", () => [new TypeBeatModDoubleTime()]),
        new("Hard Rock", () => [new TypeBeatModHardRock()]),
        new("Literate", () => [new TypeBeatModLiterate()]),
        new("a map that is not measured", () => [], Measured: false),
        new("Classic mark", () => [], Marked: true),
        new("Classic mark and Double Time", () => [new TypeBeatModDoubleTime()], Marked: true),
        new("loved", () => [], Status: "loved"),
        new("loved, Classic mark", () => [], Status: "loved", Marked: true),
        new("pending", () => [], Status: "pending"),
        new("held", () => [], Since: hold),
        new("held on a pending map", () => [], Status: "pending", Since: hold),
        new("ranked map that went back to pending", () => [], Since: "UPDATE beatmapsets SET status = 'pending' WHERE id = @setId"),
        new("Polyglot", () => [new TypeBeatModPolyglot()]),
        new("Japanese Polyglot in kana", () => [new TypeBeatModPolyglot()], Japanese: true),
        new("Japanese Polyglot in kana, Literate", () => [new TypeBeatModPolyglot(), new TypeBeatModLiterate()], Japanese: true),
        new("Japanese Polyglot in kana, Classic mark", () => [new TypeBeatModPolyglot()], Japanese: true, Marked: true),
    ];

    private readonly List<long> sets = new();
    private long userId;
    private string bearer = string.Empty;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await using var conn = await openAsync();

        userId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, verified_at) VALUES ('wc_recalc_fresh', 'wc_recalc_fresh@example.com', 'x', now()) RETURNING id");

        bearer = (await ServerFixture.IssueTokenAsync(userId)).Access;
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await using var conn = await openAsync();
        await conn.ExecuteAsync(
            """
            DELETE FROM score_tokens WHERE user_id = @userId;
            DELETE FROM scores WHERE user_id = @userId;
            DELETE FROM beatmaps WHERE set_id = ANY(@sets);
            DELETE FROM beatmapsets WHERE id = ANY(@sets);
            """,
            new { userId, sets = sets.ToArray() });
    }

    [TestCaseSource(nameof(plays))]
    public async Task ADryRunLeavesAFreshPlayAsItIs(Play play)
    {
        string osu = play.Japanese
            ? PolyglotParityTest.encode(PolyglotParityTest.japanese()[..3], BeatmapLanguage.Japanese)
            : PolyglotParityTest.encode(PolyglotParityTest.latin(), BeatmapLanguage.Other);

        Mod[] mods = play.Mods();
        var map = PolyglotParityTest.playable(PolyglotParityTest.clientDecode(osu), mods);
        // The Japanese run is a full combo, which goes past the number of its judgements; the others miss one.
        var replay = typed(map, mods, missed: play.Japanese ? -1 : 5);
        var run = TypeBeatReplayScorer.Score(map, mods, replay, TypoRule.Deferred, ComboRestoreRule.OnFix);

        await using var conn = await openAsync();
        var (setId, beatmapId, checksum) = await addMapAsync(conn, play, PolyglotParityTest.serverParse(osu));
        long id = await submitAsync(conn, beatmapId, checksum, run, mods);

        if (play.Marked)
        {
            await conn.ExecuteAsync(
                """UPDATE scores SET mods = mods || '[{"acronym":"CL"}]'::jsonb, total_score = @total, pp_version = 0 WHERE id = @id""",
                new { id, total = SetRankClassicMark.RepricedTotal(run.TotalScore) });
            await PpBackfill.RunAsync(ServerFixture.Factory.Services.GetRequiredService<Db>(), NullLogger.Instance, setId: setId);
        }

        if (play.Since is not null)
            await conn.ExecuteAsync(play.Since, new { id, setId });

        var stored = (await ScoreRecalcOperationTest.loadAsync(conn, id)).Single() with { HasReplay = true };

        if (play.Japanese)
            Assert.That(stored.MaxCombo, Is.GreaterThan(run.MaximumStatistics.Values.Sum()), $"the premise: a combo past the number of judgements ({JsonConvert.SerializeObject(run.Statistics)})");

        foreach (var mode in new[] { RecalcMode.Reproduce, RecalcMode.Supersede })
        {
            var decoded = new ReplayArchive.DecodedReplay(
                new Score { Replay = replay, ScoreInfo = new ScoreInfo { Ruleset = new TypeBeatRuleset().RulesetInfo, Mods = mods } }, map, checksum, null);

            var result = Recalculation.Run(stored, decoded, mode: mode);

            Assert.Multiple(() =>
            {
                Assert.That(result.Skip, Is.EqualTo(SkipReason.None), $"{mode}: {result.ReproductionDetail}");
                Assert.That(result.Reproduced, Is.True, $"{mode}: {result.ReproductionDetail}");
                Assert.That(result.NewTotalScore, Is.EqualTo(stored.TotalScore), $"{mode}: total");
                Assert.That(result.NewMaxCombo, Is.EqualTo(stored.MaxCombo), $"{mode}: combo");
                Assert.That(result.NewRanked, Is.EqualTo(stored.Ranked), $"{mode}: ranked");
                Assert.That(result.NewPp ?? 0, Is.EqualTo(stored.Pp).Within(1e-9), $"{mode}: pp");
                Assert.That(result.PpSettled, Is.True, $"{mode}: priced");
                Assert.That(result.Moves, Is.False, $"{mode}: a row nothing changed for is not written");
            });
        }
    }

    /// <summary>Every character of the played stream at its time, except number <paramref name="missed"/>, which is left out.</summary>
    private static Replay typed(IBeatmap map, Mod[] mods, int missed)
    {
        var replay = new Replay();
        replay.Frames.Add(TypeBeatReplayFrame.CreateConfigFrame(0, true, syllableTiming: true, firstCharTiming: true));
        replay.Frames.Add(TypeBeatReplayFrame.CreateExtendedConfigFrame(0, inputEra2: true, authoredSyllablesOnly: true,
            japaneseRomajiInput: true, japaneseInputEra2: true, japaneseInputEra3: true, japaneseCharacterTiming: true, japaneseInputScoring: true, japaneseKanaInput: true));

        bool polyglot = mods.Any(m => m is TypeBeatModPolyglot), literate = mods.Any(m => m is TypeBeatModLiterate);
        int number = 0;

        foreach (ClientLine line in map.HitObjects.OfType<TypeBeatHitObject>().OrderBy(h => h.LineIndex).Select(h => h.Line))
        {
            var cells = TypingLine.ForMods(line, literate, polyglot, polyglot ? TypeBeatModPolyglot.LanguageFor(map) : null, japaneseCharacterTiming: true).Cells;

            foreach (var cell in cells.Where(c => c.IsTypeable))
            {
                if (number++ != missed)
                    replay.Frames.Add(new TypeBeatReplayFrame(cell.TargetTime, cell.Expected));
            }
        }

        return replay;
    }

    private async Task<(long SetId, long BeatmapId, string Checksum)> addMapAsync(NpgsqlConnection conn, Play play, ParsedDifficulty map)
    {
        long setId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO beatmapsets (owner_id, title, artist, status, language) VALUES (@userId, 'Recalc', 'Harness', @status, @language) RETURNING id",
            new { userId, status = play.Status, language = play.Japanese ? "japanese" : "other" });

        sets.Add(setId);

        var beatmap = await conn.QuerySingleAsync<(long Id, string Checksum)>(
            """
            INSERT INTO beatmaps (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, ratings, played_duration_s, filename)
            VALUES (@setId, 'type!beat', 0, md5('recalc-fresh' || @setId), 40, 40, 1.5, CAST(@ratings AS jsonb), @playedDurationS, 'map.osu')
            RETURNING id, checksum_md5
            """,
            new { setId, ratings = map.RatingsJson, playedDurationS = play.Measured ? Typebeat.Web.Scoring.PerformancePoints.PlayedDurationFor(map.Lines, null) : (double?)null });

        return (setId, beatmap.Id, beatmap.Checksum);
    }

    /// <summary>Sends the run to the site as the game does and returns the id of the stored score.</summary>
    private async Task<long> submitAsync(NpgsqlConnection conn, long beatmapId, string checksum, TypeBeatReplayAccount run, Mod[] mods)
    {
        var token = await sendAsync<APIScoreToken>(HttpMethod.Post, $"/api/v2/beatmaps/{beatmapId}/solo/scores", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version_hash"] = "0123456789abcdef0123456789abcdef",
            ["beatmap_hash"] = checksum,
            ["ruleset_id"] = "0",
        }));

        // Long enough ago for the play to have been played.
        await conn.ExecuteAsync("UPDATE score_tokens SET created_at = now() - interval '400 seconds' WHERE id = @id", new { id = token.ID });

        var body = new StringContent(JsonConvert.SerializeObject(new SoloScoreInfo
        {
            Passed = true,
            TotalScore = run.TotalScore,
            TotalScoreWithoutMods = run.TotalScoreWithoutMods,
            Accuracy = run.Accuracy,
            MaxCombo = run.MaxCombo,
            Rank = run.Rank,
            Statistics = run.Statistics.Where(s => s.Value > 0).ToDictionary(s => s.Key, s => s.Value),
            MaximumStatistics = run.MaximumStatistics.Where(s => s.Value > 0).ToDictionary(s => s.Key, s => s.Value),
            Mods = mods.Select(m => new APIMod(m)).ToArray(),
        }, new JsonSerializerSettings { ReferenceLoopHandling = ReferenceLoopHandling.Ignore }));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        return (await sendAsync<MultiplayerScore>(HttpMethod.Put, $"/api/v2/beatmaps/{beatmapId}/solo/scores/{token.ID}", body)).ID;
    }

    private async Task<T> sendAsync<T>(HttpMethod method, string uri, HttpContent content)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await ServerFixture.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, $"{uri}: {(int)response.StatusCode} {body}");

        return JsonConvert.DeserializeObject<T>(body)!;
    }

    private static async Task<NpgsqlConnection> openAsync()
    {
        var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }
}
