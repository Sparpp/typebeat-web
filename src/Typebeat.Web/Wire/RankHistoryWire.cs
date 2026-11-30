using Newtonsoft.Json;

namespace Typebeat.Web.Wire;

/// <summary>
/// The user payload's <c>rank_history</c>, osu-web's <c>RankHistoryTransformer</c> shape, which the
/// client binds to <c>APIRankHistory</c> and stores on <c>Statistics.RankHistory</c>. Built by
/// <see cref="Scoring.RankHistory.ForUserAsync"/>, which documents the series and its gap rule.
/// </summary>
public sealed class RankHistoryWire
{
    /// <summary>The ruleset short name, <see cref="UserWire.PlayMode"/>.</summary>
    [JsonProperty("mode")]
    public string Mode { get; init; } = UserWire.PlayMode;

    /// <summary><see cref="Scoring.RankHistory.WindowDays"/> ranks, oldest first, 0 for a gap; the last is the live rank.</summary>
    [JsonProperty("data")]
    public int[] Data { get; init; } = [];
}

/// <summary>The user payload's <c>rank_highest</c>, osu-web's <c>RankHighestTransformer</c> shape (<c>APIUser.UserRankHighest</c>).</summary>
public sealed class RankHighestWire
{
    [JsonProperty("rank")]
    public int Rank { get; init; }

    /// <summary>When the rank was first reached, ISO 8601 UTC.</summary>
    [JsonProperty("updated_at")]
    public string UpdatedAt { get; init; } = string.Empty;
}
