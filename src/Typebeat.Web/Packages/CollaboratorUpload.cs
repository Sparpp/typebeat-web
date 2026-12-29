using System.Text;
using System.Text.RegularExpressions;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// What a collaborator's upload may change: the charts of the difficulties they accepted, and the background images
/// that only those name. Everything else has to be exactly what is online, whatever sent the upload.
/// </summary>
public static class CollaboratorUpload
{
    /// <summary>The game's SupportedExtensions.IMAGE_EXTENSIONS, what its editor takes as a background.</summary>
    private static readonly string[] image_extensions = [".jpg", ".jpeg", ".png"];

    /// <summary>
    /// What the game's editor calls a new background. Another name could be a skin element's and change every difficulty.
    /// </summary>
    private static readonly Regex new_image_name = new(@"^bg( \([1-9][0-9]*\))?\.(jpg|jpeg|png)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>All that the game's writer (LyricOsuFormat) makes. A header it gets has to be added here first.</summary>
    private static readonly string[] headers = ["[General]", "[Metadata]", "[Difficulty]", "[Events]", "[Editor]", "[TimingPoints]", "[Lyrics]"];

    /// <summary>The keys the parser here takes from either section; the game reads each in one.</summary>
    private static readonly string[] general_keys = ["AudioFilename", "PreviewTime", "LyricFont", "LyricFontFile"],
        metadata_keys = ["Title", "TitleUnicode", "Artist", "ArtistUnicode", "Creator", "Version", "Source", "Tags", "Language", "Languages", "AudioGain", "BeatmapID", "BeatmapSetID"];

    /// <summary>The two lines the game's writer puts in [Events].</summary>
    private static readonly Regex event_line = new(@"^(0,0,""[^""\\]+"",0,0|Video,-?[0-9]{1,9},""[^""\\]+"")\z");

    /// <summary>What a given chart keeps, compared as the game reads it: a title that names no original is its own.</summary>
    private static readonly (string Subject, Func<ParsedDifficulty, object> Value)[] kept =
    [
        ("The title isn't", d => d.TitleUnicode.Length > 0 ? d.TitleUnicode : d.Title),
        ("The romanised title isn't", d => d.Title),
        ("The artist isn't", d => d.ArtistUnicode.Length > 0 ? d.ArtistUnicode : d.Artist),
        ("The romanised artist isn't", d => d.Artist),
        ("The source isn't", d => d.Source),
        ("The tags aren't", d => d.Tags),
        ("The creator isn't", d => d.Creator),
        ("The language isn't", d => string.Join(BeatmapLanguages.ListSeparator, d.Languages)),
        ("The audio file isn't", d => key(d.AudioFilename)),
        ("The volume isn't", d => d.AudioGain),
        ("The video isn't", d => key(d.VideoFilename)),
        ("The start of the video isn't", d => d.VideoOffset),
    ];

    /// <summary>Why this upload is not a collaborator's to make, for them to read, or null.</summary>
    /// <param name="before">The files online.</param>
    /// <param name="ownBefore">The charts online of <paramref name="given"/>.</param>
    /// <param name="after">The whole package the upload makes.</param>
    /// <param name="given">The live difficulties they accepted.</param>
    /// <param name="usedElsewhere">The images that the other files online name, as a background or not (<see cref="ReadOnlineAsync"/>).</param>
    public static string? Refusal(IReadOnlyList<PackageFileEntry> before, IReadOnlyDictionary<long, ParsedDifficulty> ownBefore,
                                  ParsedPackage after, IReadOnlySet<long> given, IEnumerable<string> usedElsewhere)
    {
        var names = new HashSet<string>();

        foreach (var file in after.Files)
        {
            if (!names.Add(key(file.Filename)))
                return $"The map already has a file called \"{file.Filename}\"";
        }

        // One that is not online would be a new difficulty, whoever has it.
        var own = after.Difficulties.Where(d => isGiven(d, given) && ownBefore.ContainsKey(d.BeatmapId!.Value)).ToList();
        var changed = Changed(before, after, given);

        foreach (var (id, online) in ownBefore)
        {
            var sent = own.Where(d => d.BeatmapId == id).ToList();

            if (sent.Count == 0)
                return $"{online.VersionName} is missing. Only the map's owner can remove a difficulty";
            if (sent.Count > 1)
                return $"{online.VersionName} is there more than once";
            if (changed.Contains(id) && !sent[0].IsPlain)
                return $"\"{sent[0].Filename}\" could not be read. Save it in the editor and submit again";

            foreach (var (subject, value) in kept)
            {
                if (!value(sent[0]).Equals(value(online)))
                    return $"{subject} yours to change";
            }

            if (nameKey(sent[0]) != nameKey(online) && after.Difficulties.FirstOrDefault(d => d != sent[0] && nameKey(d) == nameKey(sent[0])) is { } other)
                return $"The map already has a difficulty called \"{other.VersionName}\"";
        }

        // The other charts are read as they were sent: unless they are the ones online, they are refused below.
        var others = after.Difficulties.Except(own).ToList();
        var elsewhere = usedElsewhere.Select(key).ToHashSet();
        var namesBefore = before.Select(f => key(f.Filename)).ToHashSet();
        var filesBefore = before.Select(identity).ToHashSet();
        var filesAfter = after.Files.Select(identity).ToHashSet();

        foreach (var file in before.Where(f => !filesAfter.Contains(identity(f))))
        {
            if (!isOneOf(ownBefore.Values, file) && !isOwnImage(ownBefore.Values, file))
                return $"\"{file.Filename}\" isn't yours to change";
        }

        foreach (var file in after.Files.Where(f => !filesBefore.Contains(identity(f))))
        {
            bool isNewName = !namesBefore.Contains(key(file.Filename));

            // The game leaves out a chart that is in a folder.
            if ((isNewName && file.Filename.Contains('/')) || (!isOneOf(own, file) && !isOwnImage(own, file)))
                return $"\"{file.Filename}\" isn't yours to add";
            if (isNewName && isImage(file.Filename) && !new_image_name.IsMatch(file.Filename))
                return $"\"{file.Filename}\" can't be the name of a new background. Name it like \"bg.png\" or \"bg (1).png\"";
        }

        // An image that is no difficulty's background would become theirs to replace with the next upload.
        foreach (string image in own.Select(d => d.BackgroundFilename).OfType<string>())
        {
            if (namesBefore.Contains(key(image)) && !hasBackground(ownBefore.Values.Concat(others), image))
                return $"\"{image}\" isn't yours to use";
        }

        return null;

        bool isOwnImage(IEnumerable<ParsedDifficulty> charts, PackageFileEntry file)
            => isImage(file.Filename) && hasBackground(charts, file.Filename)
               && !hasBackground(others, file.Filename) && !elsewhere.Contains(key(file.Filename));
    }

    /// <summary>The given difficulties whose chart, or the name of its file, differs from the one online.</summary>
    public static IReadOnlySet<long> Changed(IReadOnlyList<PackageFileEntry> before, ParsedPackage after, IReadOnlySet<long> given)
    {
        var online = before.Select(identity).ToHashSet();
        var changed = after.Files.Where(f => !online.Contains(identity(f))).ToList();

        return after.Difficulties.Where(d => isGiven(d, given) && changed.Any(f => isOneOf([d], f))).Select(d => d.BeatmapId!.Value).ToHashSet();
    }

    /// <summary>
    /// Whether a chart has the form the game's writer gives it. In any other, the game and the parser here can read
    /// different values.
    /// </summary>
    /// <param name="lines">All lines, without the byte order mark.</param>
    public static bool IsPlain(IReadOnlyList<string> lines)
    {
        if (!lines[0].StartsWith(BeatmapPackageParser.OsuMagic, StringComparison.Ordinal))
            return false;

        string version = lines[0][BeatmapPackageParser.OsuMagic.Length..];

        if (version.Length == 0 || !version.All(char.IsAsciiDigit))
            return false;

        string? header = null;
        var seen = new HashSet<string>();

        foreach (string line in lines.Skip(1))
        {
            string trimmed = line.Trim();

            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (trimmed.StartsWith('['))
            {
                if (!headers.Contains(line) || !seen.Add(line))
                    return false;

                header = line;
                continue;
            }

            // The game cuts them off, but not here.
            if (header != "[Metadata]" && line.Contains("//", StringComparison.Ordinal))
                return false;

            switch (header)
            {
                case null:
                    return false;

                case "[General]" or "[Metadata]":
                    string name = line.Split(':')[0].Trim();

                    if (!seen.Add(name) || (header == "[General]" ? metadata_keys : general_keys).Contains(name))
                        return false;
                    // The game knows none of the short names that count here ("en").
                    if (name is "Language" or "Languages" && line.Split(':', 2)[^1].Split(BeatmapLanguages.ListSeparator).Any(isShortName))
                        return false;
                    // The game's next save would call it "type!beat".
                    if (name == "Version" && line.Split(':', 2, StringSplitOptions.TrimEntries) is not [_, not ""])
                        return false;

                    break;

                case "[Events]":
                    if (!event_line.IsMatch(line) || !seen.Add(line.Split(',')[0]))
                        return false;

                    break;

                // The game does not trim what stands in front, and leaves the row out.
                case "[Lyrics]" when !line.StartsWith('{'):
                    return false;
            }
        }

        // Without one the game calls the difficulty "Normal".
        return seen.Contains("Version");

        static bool isShortName(string language)
            => BeatmapLanguages.Normalize(language) is { Length: > 0 } full && !full.Equals(language.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What <see cref="Refusal"/> needs of the files online: the given charts, and the images all other charts and storyboards name.</summary>
    /// <exception cref="PackageValidationException">One of them is refused by today's rules; the message names it.</exception>
    public static async Task<(IReadOnlyDictionary<long, ParsedDifficulty> Own, IReadOnlySet<string> UsedElsewhere)> ReadOnlineAsync(
        IFileStore fileStore, IReadOnlyList<PackageFileEntry> online, IReadOnlySet<long> given, CancellationToken ct)
    {
        var own = new Dictionary<long, ParsedDifficulty>();
        var usedElsewhere = new HashSet<string>();

        foreach (var file in online)
        {
            bool isChart = file.Filename.EndsWith(".osu", StringComparison.OrdinalIgnoreCase);

            if (!isChart && !file.Filename.EndsWith(".osb", StringComparison.OrdinalIgnoreCase))
                continue;

            await using var blob = await fileStore.OpenBlobReadAsync(file.Sha256, ct);
            byte[] content = BeatmapPackageParser.ReadBounded(blob, BeatmapPackageParser.MaxDifficultyBytes, $"\"{file.Filename}\" is too large");

            var chart = isChart ? BeatmapPackageParser.ParseDifficulty(file.Filename, content) : null;

            if (chart != null && isGiven(chart, given))
                own[chart.BeatmapId!.Value] = chart;
            else
                usedElsewhere.UnionWith(ImagesNamed(Encoding.UTF8.GetString(content)));
        }

        return (own, usedElsewhere);
    }

    /// <summary>Every image a chart or storyboard names, in whatever way.</summary>
    // shortcut: a storyboard's [Variables] and an animation's numbered frames are not worked out, do it once maps come with an .osb.
    public static IEnumerable<string> ImagesNamed(string text)
        => text.Split([',', ':', '"', '\r', '\n']).Select(part => part.Trim()).Where(isImage);

    private static bool isGiven(ParsedDifficulty chart, IReadOnlySet<long> given) => chart.BeatmapId is long id && given.Contains(id);

    private static bool isOneOf(IEnumerable<ParsedDifficulty> charts, PackageFileEntry file) => charts.Any(d => d.Filename == file.Filename);

    private static bool hasBackground(IEnumerable<ParsedDifficulty> charts, string image) => charts.Any(d => key(d.BackgroundFilename) == key(image));

    private static bool isImage(string filename) => image_extensions.Contains(Path.GetExtension(filename), StringComparer.OrdinalIgnoreCase);

    /// <summary>The same for two difficulties the game's editor refuses to have side by side, since their files would be called the same.</summary>
    private static string nameKey(ParsedDifficulty chart)
        => string.Concat(chart.VersionName.Where(c => c >= ' ' && !"\"<>|:*?\\/".Contains(c))).ToUpperInvariant();

    /// <summary>A file the upload left alone has the same.</summary>
    private static (string Filename, string Sha256) identity(PackageFileEntry file) => (file.Filename, file.Sha256Hex);

    /// <summary>
    /// The same for two names the game or the site takes for one file. The site's lower() folds a Kelvin sign and a dotted I.
    /// </summary>
    private static string key(string? filename)
        => BeatmapPackageParser.NormalizeFilename(filename ?? string.Empty).Replace('\u0130', 'i').ToUpperInvariant().ToLowerInvariant();
}
