namespace Typebeat.Web;

/// <summary>
/// Picks between a beatmapset's romanized title/artist and its original (non-romanized) text,
/// the Settings &gt; Preferences "show original title/artist" toggle. Falls back to the other one
/// whenever the chosen one is blank (a set that never had an original, or an original title nobody
/// romanized), so neither side of the toggle can render an empty title. The game falls back the same way.
/// </summary>
public static class MetadataDisplay
{
    public static string Pick(string romanized, string? original, bool preferOriginal)
        => !string.IsNullOrWhiteSpace(original) && (preferOriginal || string.IsNullOrWhiteSpace(romanized)) ? original : romanized;

    /// <summary>
    /// The romanized pick as an SQL expression, for names that leave the site as plain text.
    /// <paramref name="column"/> is <c>title</c> or <c>artist</c> of the beatmapsets row <paramref name="alias"/>.
    /// </summary>
    public static string RomanizedSql(string alias, string column)
        => $"(CASE WHEN btrim({alias}.{column}) = '' THEN {alias}.{column}_unicode ELSE {alias}.{column} END)";
}
