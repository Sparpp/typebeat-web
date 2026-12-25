using Typebeat.Web.Packages.Lyrics;

namespace Typebeat.Web.Packages;

/// <summary>
/// Semantic upload invariants (all 422-able via <see cref="PackageValidationException"/>), mirroring
/// osu-server-beatmap-submission's rules per the M3 recon (result.bss.metadata_rules): every diff
/// decodes (parser-side), cross-diff metadata consistency, creator == uploader, diff count bounds,
/// embedded ids match the target set + allocated beatmap ids, and at least one audio file, whose
/// content the game can decode (<see cref="AudioFormatProbe"/>).
/// </summary>
public static class PackageValidator
{
    public const int MaxDifficulties = 128;

    /// <summary>
    /// Entries in one package; <see cref="BeatmapPackageParser.Parse"/> refuses more before reading
    /// any. An empty entry costs its uploader about 90 bytes and the ingest a manifest row and
    /// several statements, so the size limit alone allows a million. A real set has a few dozen.
    /// </summary>
    public const int MaxFiles = 2000;

    /// <summary>What the game lets through (its UploadSizeLimit). The request around it may be a little larger (<see cref="Endpoints.BssEndpoints.MaxUploadBodyBytes"/>).</summary>
    public const long MaxPackageBytes = 100L * 1024 * 1024;

    /// <summary>
    /// Per-file cap for a bundled lyric font (backlog 291), mirroring the game editor's own
    /// bundling rule (TypeBeatSetupSection.MAX_BUNDLED_FONT_BYTES): the client refuses to bundle
    /// a font over 5 MiB, so a bigger one in a package never came from the editor.
    /// </summary>
    public const long MaxFontBytes = 5 * 1024 * 1024;

    /// <summary>Lyric letters in one upload, spaces and originals included, all difficulties together. Real ones reach 11,037.</summary>
    public const int MaxLyricLetters = 50_000;

    /// <summary>The same for one lyric line. Real ones reach 205.</summary>
    public const int MaxLineLetters = 500;

    /// <summary>
    /// Minutes from a difficulty's first lyric to its last. The rating reads at most 30
    /// (<see cref="LyricDifficulty"/>), which Half Time, at 0.75x, makes of 22.5.
    /// </summary>
    public const int MaxLyricMinutes = 22;

    internal static readonly string TooManyLyrics = FormattableString.Invariant($"Too many lyrics, maximum of {MaxLyricLetters:N0} characters reached");

    internal static string LineTooLong(string filename, int line) => $"\"{filename}\": lyric line {line} is too long; the maximum is {MaxLineLetters} letters";

    /// <param name="package">The parsed upload.</param>
    /// <param name="targetSetId">The set being submitted to (route id).</param>
    /// <param name="allocatedBeatmapIds">Beatmap ids the server has allocated for this set.</param>
    /// <param name="uploaderUsername">
    /// Current username of the authenticated uploader. Null for a collaborator, whose chart keeps the creator it has
    /// online (<see cref="CollaboratorUpload"/>).
    /// </param>
    public static void Validate(
        ParsedPackage package,
        long targetSetId,
        IReadOnlyCollection<long> allocatedBeatmapIds,
        string? uploaderUsername)
    {
        if (package.PackageSize > MaxPackageBytes)
            throw new PackageValidationException($"The package exceeds the {MaxPackageBytes / (1024 * 1024)} MB size limit");

        int diffCount = package.Difficulties.Count;

        if (diffCount == 0)
            throw new PackageValidationException("The package contains no difficulty (.osu) files");

        if (diffCount > MaxDifficulties)
            throw new PackageValidationException($"The package contains {diffCount} difficulties; the maximum is {MaxDifficulties}");

        // First, because everything after this does work for every word. The two parses keep
        // different lines, so a difficulty is as long as the longer of them.
        if (package.Difficulties.Sum(d => Math.Max(lyricLetters(d, d.Lines), lyricLetters(d, d.PolyglotLines))) > MaxLyricLetters)
            throw new PackageValidationException(TooManyLyrics);

        foreach (var diff in package.Difficulties)
        {
            double minutes = Math.Max(lyricMinutes(diff.Lines), lyricMinutes(diff.PolyglotLines));

            if (minutes > MaxLyricMinutes)
                throw new PackageValidationException(FormattableString.Invariant($"\"{diff.Filename}\": the lyrics run for {minutes:0.0} minutes; the maximum is {MaxLyricMinutes} minutes"));
        }

        // Duplicate archive paths would collide in the version manifest (and on case-insensitive
        // filesystems); the game's own file stores are case-insensitive, so compare that way.
        var seenFilenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in package.Files)
        {
            if (!seenFilenames.Add(file.Filename))
                throw new PackageValidationException($"The package contains \"{file.Filename}\" more than once");
        }

        // The bundled lyric font (backlog 291), on the game editor's own bundling rules
        // (TypeBeatSetupSection): a .ttf, the one kind the game shows, at most ONE per set, under
        // MaxFontBytes. Any other kind of font is refused outright rather than admitted as an
        // ordinary set file: the game would show the default font in its place. Maps uploaded
        // before 2026-12-22 can still carry an .otf or a .woff2, until their next update.
        string? fontFilename = null;

        foreach (var file in package.Files)
        {
            string extension = Path.GetExtension(file.Filename).ToLowerInvariant();

            if (extension is ".otf" or ".woff2" or ".ttc" or ".otc")
                throw new PackageValidationException($"\"{file.Filename}\" can't be used for lyrics; use a .ttf font instead");

            if (extension != ".ttf")
                continue;

            if (file.Size > MaxFontBytes)
                throw new PackageValidationException($"Font file \"{file.Filename}\" exceeds the {MaxFontBytes / (1024 * 1024)} MiB font size limit");

            if (fontFilename != null)
                throw new PackageValidationException($"The package contains more than one font file (\"{fontFilename}\" and \"{file.Filename}\"); a set may bundle at most one");

            fontFilename = file.Filename;
        }

        // Cross-difficulty metadata must be a single value (recon: BeatmapPackageParser
        // getSingleValueFrom throws for artist/title/source/tags/creator mismatches).
        requireSingle(package, d => d.Title, "Title");
        requireSingle(package, d => d.Artist, "Artist");
        requireSingle(package, d => d.Source, "Source");
        requireSingle(package, d => d.Tags, "Tags");
        requireSingle(package, d => d.Creator, "Creator");

        // Creator is force-set to the uploader; a package authored under another name is rejected
        // (case-insensitive: users.username is citext).
        string creator = package.Difficulties[0].Creator;

        if (uploaderUsername != null && !string.Equals(creator, uploaderUsername, StringComparison.OrdinalIgnoreCase))
            throw new PackageValidationException($"Beatmap creator \"{creator}\" does not match the uploader \"{uploaderUsername}\".");

        var usedBeatmapIds = new HashSet<long>();

        foreach (var diff in package.Difficulties)
        {
            if (diff.BeatmapSetId != targetSetId)
            {
                throw new PackageValidationException(
                    $"\"{diff.Filename}\" declares BeatmapSetID {diff.BeatmapSetId?.ToString() ?? "(none)"} but is being submitted to set {targetSetId}");
            }

            if (diff.BeatmapId is not long beatmapId || !allocatedBeatmapIds.Contains(beatmapId))
            {
                throw new PackageValidationException(
                    $"\"{diff.Filename}\" declares BeatmapID {diff.BeatmapId?.ToString() ?? "(none)"}, which was not allocated for this set");
            }

            if (!usedBeatmapIds.Add(beatmapId))
                throw new PackageValidationException($"BeatmapID {beatmapId} is declared by more than one difficulty");

            if (string.IsNullOrEmpty(diff.AudioFilename))
                throw new PackageValidationException($"\"{diff.Filename}\" declares no AudioFilename");

            if (!seenFilenames.Contains(BeatmapPackageParser.NormalizeFilename(diff.AudioFilename)))
                throw new PackageValidationException($"Audio file \"{diff.AudioFilename}\" referenced by \"{diff.Filename}\" is missing from the package");

            // THE AUDIO CONTENT RULE (AudioFormatProbe, mirrored by the game's importer): the file
            // must be audio the game decodes on every platform, judged by its content and not its
            // name. Upload only, like the rules below: the parser records the probe and never
            // throws for it, and no backfill or sweep validates.
            if (package.AudioProbes.TryGetValue(BeatmapPackageParser.NormalizeFilename(diff.AudioFilename), out var audio) && !audio.IsSupported)
            {
                string file = $"Audio file \"{diff.AudioFilename}\" referenced by \"{diff.Filename}\"";

                // No platform plays content that is not audio at all, so it is not called a platform
                // gap; only a video container is told that a video cannot be the audio.
                if (AudioFormatProbe.IsNotAudio(audio))
                {
                    throw new PackageValidationException(
                        $"{file} isn't readable audio ({audio.Description}). Use MP3 or OGG");
                }

                throw new PackageValidationException(
                    $"{file} is {audio.Description}. Use MP3 or OGG");
            }

            // WORD OBJECTS: holds a play could not honour. Upload only: the
            // backfills re-parse stored maps through ParseDifficulty and must never throw, so this
            // lives here and not in the parser.
            if (WordObjectsValidation.FirstProblem(diff.Lines) is { } problem)
                throw new PackageValidationException($"\"{diff.Filename}\": {problem}");

            // THE ORIGINAL TEXT (backlog 330): a word the game's romaniser could not spell is stored
            // with no typed text until the mapper gives it one. The game's editor refuses to submit
            // such a draft; this is the same refusal for any client that does not.
            if (diff.UnromanisedWords.Count > 0)
            {
                throw new PackageValidationException(
                    $"\"{diff.Filename}\" has {diff.UnromanisedWords.Count} word(s) with no romanisation: "
                    + string.Join(", ", diff.UnromanisedWords.Distinct().Take(5).Select(Typeability.Escape)));
            }
        }
    }

    /// <summary>The letters of <paramref name="lines"/>, spaces and originals included.</summary>
    /// <exception cref="PackageValidationException">One line has more than <see cref="MaxLineLetters"/>.</exception>
    private static long lyricLetters(ParsedDifficulty diff, IReadOnlyList<LyricLine> lines)
    {
        long letters = 0;

        for (int i = 0; i < lines.Count; i++)
        {
            LyricLine line = lines[i];
            int onLine = line.RawText.Length + (line.Original?.Length ?? 0) + line.Units.Sum(u => u.Original?.Length ?? 0);

            if (onLine > MaxLineLetters)
                throw new PackageValidationException(LineTooLong(diff.Filename, i + 1));

            letters += onLine;
        }

        return letters;
    }

    private static double lyricMinutes(IReadOnlyList<LyricLine> lines)
        => lines.Count == 0 ? 0 : (lines.Max(l => l.EndTime) - lines.Min(l => l.StartTime)) / 60000;

    private static void requireSingle(ParsedPackage package, Func<ParsedDifficulty, string> selector, string what)
    {
        string expected = selector(package.Difficulties[0]);

        foreach (var diff in package.Difficulties)
        {
            if (!string.Equals(selector(diff), expected, StringComparison.Ordinal))
                throw new PackageValidationException($"{what} differs between difficulties; it must be identical across the whole set");
        }
    }
}
