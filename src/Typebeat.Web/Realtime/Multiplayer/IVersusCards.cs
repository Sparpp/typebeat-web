using Typebeat.Web.Data;
using Typebeat.Web.Scoring;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>What a Versus match asks of the players' scores and the ranked songs.</summary>
public interface IVersusCards
{
    Task<VersusSkill> SkillAsync(int userId);

    /// <summary>
    /// A shuffled deck for these players, one item per card with its beatmap, checksum and star rating set.
    /// Empty when too few songs in these languages suit them all.
    /// </summary>
    Task<IReadOnlyList<MultiplayerPlaylistItem>> DealAsync(IReadOnlyCollection<VersusSkill> players, IReadOnlyCollection<string> languages);
}

/// <summary>Skills and decks off the stored scores and maps.</summary>
public sealed class VersusCards(Db db) : IVersusCards
{
    public async Task<VersusSkill> SkillAsync(int userId)
    {
        await using var conn = await db.OpenAsync();
        return await VersusSkills.OfAsync(conn, userId, default);
    }

    public async Task<IReadOnlyList<MultiplayerPlaylistItem>> DealAsync(IReadOnlyCollection<VersusSkill> players, IReadOnlyCollection<string> languages)
    {
        await using var conn = await db.OpenAsync();

        return (await VersusDeck.DealAsync(conn, players, languages, Random.Shared, default))
               .Select(c => new MultiplayerPlaylistItem { BeatmapID = (int)c.BeatmapId, BeatmapChecksum = c.Checksum, StarRating = c.Stars })
               .ToList();
    }
}
