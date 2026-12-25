using System.Globalization;
using Typebeat.Web.Search;

namespace Typebeat.Web;

/// <summary>
/// Accuracy, completion and star ratings as the site shows them: cut to two decimals, never rounded up, as the game shows
/// them (its <c>FormatUtils</c>), so 89.999% never reads as 90% and a play reads the same in both places. A value within float
/// noise of a step counts as that step (<see cref="BeatmapSearchSql.STAR_FLOOR_EPSILON"/>, which the site's star search uses too).
/// The scripts that show either have the same rule: <c>fmtAccuracy</c> and <c>fmtStars</c> in typebeat-player.js, <c>formatStars</c> in play.js.
/// </summary>
public static class CutNumber
{
    /// <summary>0..1 as a percentage: "97.53%".</summary>
    public static string Percent(double fraction)
        => (Math.Floor(fraction * 10000 + BeatmapSearchSql.STAR_FLOOR_EPSILON) / 100).ToString("0.00", CultureInfo.InvariantCulture) + "%";

    /// <summary>A star rating, with one decimal at least: "5.0", "4.2", "4.25".</summary>
    public static string Stars(double stars)
        => (Math.Floor(stars * 100 + BeatmapSearchSql.STAR_FLOOR_EPSILON) / 100).ToString("0.0#", CultureInfo.InvariantCulture);
}
