using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Endpoints;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Social;

/// <summary>
/// Map reviews in the editor (backlog 553, 068_map_reviews.sql): a signed-in player flags problems on somebody
/// else's pending or WIP map, and its owner marks each flag fixed or won't fix. One place owns the constants, the
/// flag predicate, the limiters and the SQL, the shape of <see cref="BeatmapsetComments"/>, so the game's routes
/// (Endpoints/MapReviewEndpoints.cs) stay thin. Not the rank levers, which are <see cref="BeatmapsetReview"/>.
///
/// <para>
/// A review belongs to one ROUND, the owner's latest upload (<see cref="RoundSql"/>); a collaborator's upload does not
/// start one, and neither does an admin stem cut or a status change. Only a review of the current round takes new
/// flags, withdrawals or answers. Nothing here writes a notification row: reviews reach the editor, the set's owner
/// hears of new ones only because their own game asks (<see cref="ActivityAsync"/>, backlog 556), and a reviewer
/// hears of the owner's answers the same way (backlog 572).
/// </para>
///
/// <para>
/// An answer is stored when the owner gives it, but only the people making the map see it before it is announced, with
/// the owner's next upload (<see cref="AnnounceAnswersAsync"/>). Until then the map everyone else can open does not have
/// the fix, so for them the flag stays as it was last announced (<see cref="AnnouncedStatusSql"/>).
/// </para>
///
/// <para>
/// Every read drops deleted reviews, withdrawn flags and reviews whose author has since been restricted, the
/// site-wide delisting convention. Permission is the SQL's WHERE wherever it can be, so an unpermitted target
/// matches no row and the route answers 404, never 401 or 403 (the game signs the player out on those).
/// </para>
/// </summary>
public static class MapReviews
{
    public const string KindEarly = "early";
    public const string KindLate = "late";
    public const string KindSubdivisions = "subdivisions";
    public const string KindOther = "other";

    public const string SeverityMustFix = "must_fix";
    public const string SeveritySuggestion = "suggestion";

    public const string ScopeWord = "word";
    public const string ScopeLines = "lines";
    public const string ScopeDifficulty = "difficulty";
    public const string ScopeSet = "set";

    /// <summary>
    /// One field on the editor's setup or timing screen. It names no difficulty, as a whole-set flag does, and carries
    /// the screen, the field's key and its label in place of an anchor.
    /// </summary>
    public const string ScopeSetting = "setting";

    public const string ScreenSetup = "setup";
    public const string ScreenTiming = "timing";

    public const string PartWhole = "whole";
    public const string PartStart = "start";
    public const string PartEnd = "end";
    public const string PartBoundary = "boundary";

    public const string StatusOpen = "open";
    public const string StatusFixed = "fixed";
    public const string StatusWontFix = "wont_fix";

    /// <summary>Marks each cut in a <c>target_split</c>, as in <c>wa|nna</c>.</summary>
    public const char SplitCut = '|';

    // ---- ranges, each mirrored by a CHECK in 068_map_reviews.sql ----

    public const int MaxIndex = 100000;
    public const int MaxLineCount = 100000;
    public const double MinMs = -60000;
    public const double MaxMs = 36000000;
    public const int MaxWordTextLength = 200;
    public const int MaxLineTextLength = 400;
    public const int MaxTargetCount = 64;

    /// <summary>How many more characters than its word a split may have: one per cut.</summary>
    public const int MaxSplitCuts = 63;

    public const int MaxTextLength = 500;
    public const int MaxNoteLength = 300;

    /// <summary>The longest setting key or label, each at least one character.</summary>
    public const int MaxSettingLength = 200;

    // ---- caps ----

    public const int MaxLiveFlagsPerReview = 300;

    /// <summary>Flag rows per review counting withdrawn ones, so withdraw-and-resubmit cannot grow a review forever.</summary>
    public const int MaxFlagRowsPerReview = 600;

    public const int MaxFlagsPerRequest = 300;

    /// <summary>Reviews per set, reviewer and round counting deleted ones, so delete-and-restart is bounded too.</summary>
    public const int MaxReviewsPerRound = 3;

    /// <summary>Flags one player may create in a day, across every set.</summary>
    public const int MaxFlagsPerDay = 2000;

    /// <summary>Reviews one listing sends.</summary>
    public const int MaxListedReviews = 20;

    // ---- limiters, keyed on the caller's user id; checked last, so a refused request never burns budget ----

    public static readonly FixedWindowLimiter ListLimiter = new(120, TimeSpan.FromMinutes(5));
    public static readonly FixedWindowLimiter SubmitLimiter = new(20, TimeSpan.FromMinutes(5));
    public static readonly FixedWindowLimiter ResolveLimiter = new(600, TimeSpan.FromMinutes(5));
    public static readonly FixedWindowLimiter WithdrawLimiter = new(300, TimeSpan.FromMinutes(5));

    /// <summary>A reviewer changing a sent flag (backlog 584), one request per edit like a withdrawal.</summary>
    public static readonly FixedWindowLimiter EditLimiter = new(300, TimeSpan.FromMinutes(5));

    /// <summary>Hiding and deleting share one budget.</summary>
    public static readonly FixedWindowLimiter ManageLimiter = new(60, TimeSpan.FromMinutes(5));

    /// <summary>
    /// The activity feed. The game asks once at sign-in and then every five minutes, a few pages at a time when it is
    /// catching up, so this is far above what one game spends.
    /// </summary>
    public static readonly FixedWindowLimiter ActivityLimiter = new(120, TimeSpan.FromMinutes(5));

    /// <summary>
    /// The review copy (backlog 557): the game asks when a reviewer starts a review or converts local changes and the
    /// copy it cached no longer matches the listing, which is a few times per map at most.
    /// </summary>
    public static readonly FixedWindowLimiter CopyLimiter = new(60, TimeSpan.FromMinutes(5));

    /// <summary>
    /// One file of the review copy each. A copy fetches only the files the reviewer does not already have, never the
    /// video, so this is a set's whole file list several times over.
    /// </summary>
    public static readonly FixedWindowLimiter CopyFileLimiter = new(1200, TimeSpan.FromMinutes(5));

    /// <summary>The most entries a listing's <c>osu_history</c> carries; past it the oldest versions are dropped.</summary>
    public const int MaxOsuHistory = 1000;

    // ---- the activity feed: the owner's (backlog 556), the reviewer's (backlog 572) and the uploads to shared maps ----

    /// <summary>An activity item for a review its author started after the cursor.</summary>
    public const string ActivityReview = "review";

    /// <summary>An activity item for flags added after the cursor to a review started before it.</summary>
    public const string ActivityFlags = "flags";

    /// <summary>
    /// An activity item for the set owner's answers, after the cursor, to flags of one of the caller's own reviews.
    /// Only sent when the request opts in with <see cref="ActivityAnswersParameter"/>.
    /// </summary>
    public const string ActivityAnswers = "answers";

    /// <summary>
    /// An activity item for new versions somebody else uploaded, after the cursor, of a map the caller owns or
    /// collaborates on. Only sent when the request opts in with <see cref="ActivityUploadsParameter"/>.
    /// </summary>
    public const string ActivityUpload = "upload";

    /// <summary>
    /// An activity item for an invite to a difficulty, sent to the caller after the cursor and still open. Only sent when
    /// the request opts in with <see cref="ActivityInvitesParameter"/>.
    /// </summary>
    public const string ActivityInvite = "invite";

    /// <summary>
    /// The query parameter a request sets to <c>1</c> to be sent <see cref="ActivityAnswers"/> items too. A game
    /// from before them reads every item as a review or flags item, so without it the answer is exactly what it was
    /// before they existed.
    /// </summary>
    public const string ActivityAnswersParameter = "answers";

    /// <summary>The same for <see cref="ActivityUpload"/> items.</summary>
    public const string ActivityUploadsParameter = "uploads";

    /// <summary>The same for <see cref="ActivityInvite"/> items.</summary>
    public const string ActivityInvitesParameter = "invites";

    /// <summary>
    /// Submissions, and with <see cref="ActivityAnswersParameter"/> answers to single flags and with
    /// <see cref="ActivityUploadsParameter"/> uploaded versions too, that one activity answer covers, oldest first. Each
    /// review's are merged into one item, and so are each uploader's to one map, so an answer has at most this many
    /// items; past it the answer says there is more.
    /// </summary>
    public const int MaxActivitySubmissions = 50;

    /// <summary>
    /// How far behind the database clock an activity answer ends. A submission or an answer to a flag stamps its rows
    /// once it holds its locks (<see cref="StampAsync"/>) and commits a moment later, so by the time the clock is this
    /// far past a stamp the rows carrying it are visible. Ending every answer here means a row can never become visible
    /// behind a cursor that has already gone past it, at the cost of hearing of a review this much later.
    /// </summary>
    public static readonly TimeSpan ActivitySettle = TimeSpan.FromSeconds(30);

    // ---- what the player reads when a request is refused ----

    /// <summary>
    /// Every 404. The commonest case is a write to a review or flag that was deleted (or delisted) since the player
    /// loaded the list, so it says so rather than echoing a bare status.
    /// </summary>
    public const string NotFoundMessage = "This map, review or flag is no longer available";
    public const string OwnMapMessage = "You can't review your own map";
    public const string NotReviewableMessage = "This map can't be reviewed right now";
    public const string NewerVersionMessage = "This map has a newer version. Update it before reviewing";
    public const string DifficultyGoneMessage = "This difficulty is no longer part of the map";
    public const string OlderVersionMessage = "This review is of an older version of the map";
    public const string FlagAnsweredMessage = "The owner has already answered this flag";
    public const string ReviewAnsweredMessage = "The owner has already answered this review";
    public const string FlagLimitMessage = "This review has reached its flag limit";
    public const string RequestSizeMessage = "Send between 1 and 300 flags at a time";
    public const string ReviewLimitMessage = "You've already reviewed this version";
    public const string DailyLimitMessage = "Too many flags today, try again tomorrow";
    public const string TooFastMessage = "Too fast, wait a few minutes and try again";
    public const string UnreadableMessage = "Couldn't read that request";
    public const string InvalidCharacterMessage = "That text contains an invalid character";

    /// <summary>A review copy's file could not be read from storage just now (a 503 the game may retry).</summary>
    public const string FilesUnavailableMessage = "This map's files can't be fetched right now. Please try again in a moment";

    private static readonly HashSet<string> kinds = [KindEarly, KindLate, KindSubdivisions, KindOther];
    private static readonly HashSet<string> severities = [SeverityMustFix, SeveritySuggestion];
    private static readonly HashSet<string> scopes = [ScopeWord, ScopeLines, ScopeDifficulty, ScopeSet, ScopeSetting];
    private static readonly HashSet<string> parts = [PartWhole, PartStart, PartEnd, PartBoundary];
    private static readonly HashSet<string> screens = [ScreenSetup, ScreenTiming];

    /// <summary>
    /// Whether a flag of <paramref name="scope"/> names no difficulty: a whole-set flag and a setting flag, both shown
    /// on every difficulty of the set.
    /// </summary>
    public static bool NamesNoDifficulty(string? scope) => scope is ScopeSet or ScopeSetting;

    /// <summary>
    /// Whether a stored status may be reviewed: pending and WIP only. 'hidden' is also sent as "wip" on the wire, so
    /// this never reads the wire string.
    /// </summary>
    public static bool IsReviewableStatus(string dbStatus) => dbStatus is "pending" or "wip";

    /// <summary>
    /// Whether <paramref name="user"/> moderates reviews on a set: a map reviewer who is not
    /// <paramref name="involved"/> in it (<see cref="Collaborators.InvolvedSql"/>), or any admin. A map reviewer does
    /// not moderate the reviews of a map they worked on, as they may not rank it either.
    /// </summary>
    public static bool IsModerator(AuthedUser user, bool involved) => user.IsAdmin || (user.CanReviewMaps && !involved);

    /// <summary>
    /// Why a submitted flag is refused, or null when it may be stored. The single predicate over a flag's own fields
    /// (kind, severity, scope, anchor, snapshot, detail and their ranges), mirrored by the game so it never sends a
    /// refused flag, and by the CHECKs in 068. Which difficulty it names is checked apart from it
    /// (<see cref="DifficultyRefusal"/>), since only the server knows the set.
    /// </summary>
    public static string? Refusal(MapReviewFlagInput? flag)
    {
        if (flag == null)
            return "A flag is empty";

        if (flag.Kind == null || !kinds.Contains(flag.Kind))
            return "A flag has an unknown kind";

        if (flag.Severity == null || !severities.Contains(flag.Severity))
            return "A flag has an unknown severity";

        if (flag.Scope == null || !scopes.Contains(flag.Scope))
            return "A flag is attached to an unknown kind of place";

        if (flag.Part != null && !parts.Contains(flag.Part))
            return "A flag is attached to an unknown part of a word";

        bool shaped = flag.Scope switch
        {
            ScopeWord => flag.LineIndex != null && flag.UnitIndex != null && flag.Part != null && flag.LineText != null
                         && flag.WordText != null && flag.AnchorMs != null && flag.WordStartMs != null && flag.WordEndMs != null
                         && flag.LineCount == null
                         && (flag.BoundaryIndex != null) == (flag.Part == PartBoundary),
            ScopeLines => flag.LineIndex != null && flag.LineCount != null && flag.LineText != null && flag.AnchorMs != null
                          && flag.UnitIndex == null && flag.Part == null && flag.BoundaryIndex == null && flag.WordText == null
                          && flag.WordStartMs == null && flag.WordEndMs == null,
            _ => flag.LineIndex == null && flag.LineCount == null && flag.UnitIndex == null && flag.Part == null
                 && flag.BoundaryIndex == null && flag.LineText == null && flag.WordText == null && flag.AnchorMs == null
                 && flag.WordStartMs == null && flag.WordEndMs == null,
        };

        // A setting flag carries its screen, key and label in place of an anchor; every other flag carries none of them.
        bool setting = flag.Scope == ScopeSetting;

        if (setting != (flag.SettingScreen != null) || setting != (flag.SettingKey != null) || setting != (flag.SettingLabel != null))
            shaped = false;

        if (!shaped)
            return "A flag's place on the map is not complete";

        if (setting)
        {
            if (flag.Kind != KindOther)
                return "A flag on a setting can only be a note";

            if (!screens.Contains(flag.SettingScreen!))
                return "A flag is on an unknown editor screen";

            if (flag.SettingKey!.Length is < 1 or > MaxSettingLength || flag.SettingLabel!.Length is < 1 or > MaxSettingLength)
                return $"A setting's key and label must be 1 to {MaxSettingLength} characters";

            if (hasNul(flag.SettingScreen) || hasNul(flag.SettingKey) || hasNul(flag.SettingLabel))
                return InvalidCharacterMessage;
        }

        if (flag.Part != null)
        {
            bool partFits = flag.Kind switch
            {
                KindOther => flag.Part == PartWhole,
                KindSubdivisions => flag.Part is PartWhole or PartBoundary,
                _ => true,
            };

            if (!partFits)
                return "This kind of flag can't be placed on that part of a word";
        }

        if (!indexInRange(flag.LineIndex) || !indexInRange(flag.UnitIndex) || !indexInRange(flag.BoundaryIndex)
            || flag.LineCount is < 1 or > MaxLineCount)
            return "A flag's place on the map is out of range";

        if (!timeInRange(flag.AnchorMs) || !timeInRange(flag.WordStartMs) || !timeInRange(flag.WordEndMs) || !timeInRange(flag.TargetMs))
            return "A flag's time is out of range";

        if (flag.WordText is { Length: < 1 or > MaxWordTextLength })
            return $"A flagged word must be 1 to {MaxWordTextLength} characters";

        if (flag.LineText is { Length: > MaxLineTextLength })
            return $"A flag's line text must be at most {MaxLineTextLength} characters";

        if (hasNul(flag.WordText) || hasNul(flag.LineText) || hasNul(flag.TargetSplit) || hasNul(flag.Text))
            return InvalidCharacterMessage;

        // A flag that can carry a time may also carry a written comment, with or without the time (the game reads a
        // time out of the comment). Mirrored in the game's ReviewFlagDetail.Refusal.
        bool timeable = (flag.Kind is KindEarly or KindLate && flag.Scope is ScopeWord or ScopeLines)
                        || (flag.Kind == KindSubdivisions && flag.Part == PartBoundary);
        bool comment = flag.Text != null && timeable && flag.TargetCount == null && flag.TargetSplit == null;

        int details = (flag.TargetMs != null ? 1 : 0) + (flag.TargetCount != null ? 1 : 0)
                      + (flag.TargetSplit != null ? 1 : 0) + (flag.Text != null && !comment ? 1 : 0);

        if (details > 1)
            return "A flag can carry only one detail";

        if (flag.TargetMs != null && !timeable)
            return "This flag can't carry a time";

        if (flag.TargetCount != null)
        {
            if (flag.Kind != KindSubdivisions || flag.Scope != ScopeWord)
                return "Only a subdivisions flag on a word can carry a number of pieces";

            if (flag.TargetCount is < 1 or > MaxTargetCount)
                return $"A word can have 1 to {MaxTargetCount} pieces";
        }

        if (flag.TargetSplit != null)
        {
            if (flag.Kind != KindSubdivisions || flag.Scope != ScopeWord)
                return "Only a subdivisions flag on a word can carry a split";

            // WordText is present: the scope is word.
            if (flag.TargetSplit.Length > flag.WordText!.Length + MaxSplitCuts
                || flag.TargetSplit.Replace(SplitCut.ToString(), string.Empty, StringComparison.Ordinal) != flag.WordText)
                return "A split must be the flagged word with | at each cut";
        }

        if (flag.Text != null)
        {
            if (flag.Kind != KindOther && !comment)
                return "Only an other or timing flag can carry text";

            if (flag.Text.Length is < 1 or > MaxTextLength)
                return $"A flag's text must be 1 to {MaxTextLength} characters";
        }

        return null;
    }

    /// <summary>
    /// Why a flag that passed <see cref="Refusal"/> names its difficulty wrongly, or null: every flag but a whole-set
    /// or setting one names a difficulty and the checksum it was placed on; those two name none (a checksum, if sent,
    /// is ignored).
    /// </summary>
    public static string? DifficultyRefusal(MapReviewFlagInput flag)
    {
        if (NamesNoDifficulty(flag.Scope))
            return flag.BeatmapId == null ? null : "A flag on the whole set or a setting can't name a difficulty";

        if (flag.BeatmapId == null)
            return "A flag must name its difficulty";

        if (string.IsNullOrEmpty(flag.BeatmapMd5))
            return "A flag must carry its difficulty's checksum";

        return null;
    }

    /// <summary>Why a resolve body is refused, or null: <c>wont_fix</c> needs a reason, the others take none.</summary>
    public static string? ResolutionRefusal(string? status, string? note)
    {
        switch (status)
        {
            case StatusWontFix:
                if (note is not { Length: >= 1 and <= MaxNoteLength })
                    return $"Say why in 1 to {MaxNoteLength} characters";

                return hasNul(note) ? InvalidCharacterMessage : null;

            case StatusFixed:
            case StatusOpen:
                return note == null ? null : "Only won't fix takes a reason";

            default:
                return "That is not a flag status";
        }
    }

    /// <summary>Postgres text cannot hold U+0000, so a field carrying one is refused here rather than failing the insert.</summary>
    private static bool hasNul(string? text) => text != null && text.Contains('\0');

    private static bool indexInRange(int? index) => index is null or (>= 0 and <= MaxIndex);

    private static bool timeInRange(double? ms) => ms is not { } v || (double.IsFinite(v) && v >= MinMs && v <= MaxMs);

    // ---- set gate ----

    /// <summary>
    /// The set's owner and stored status, or null when there is no such set. With <paramref name="forShare"/> the row
    /// is read <c>FOR SHARE</c>, so a status change cannot commit until the caller's transaction does.
    /// </summary>
    public static Task<MapReviewSet?> FindSetAsync(NpgsqlConnection conn, long setId, NpgsqlTransaction? tx, bool forShare, CancellationToken ct)
        => conn.QuerySingleOrDefaultAsync<MapReviewSet?>(new CommandDefinition(
            $"""
             SELECT s.id AS Id, s.owner_id AS OwnerId, s.status AS Status
             FROM beatmapsets s
             WHERE s.id = @setId
             {(forShare ? "FOR SHARE" : string.Empty)}
             """,
            new { setId }, transaction: tx, cancellationToken: ct));

    /// <summary>
    /// Takes the set's ingest lock for the transaction, the key <c>PackageIngest.BeginSetScopeAsync</c> and the stem
    /// backfill take, so no version can be cut between a submission's checks and its insert.
    /// </summary>
    public static Task LockSetAsync(NpgsqlConnection conn, long setId, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('bss-set-ingest:' || @setId::text, 0))",
            new { setId }, transaction: tx, cancellationToken: ct));

    /// <summary>
    /// Takes the reviewer's flag-budget lock for the transaction, so two submissions by one player to different sets
    /// cannot both pass the daily cap on the same count. Always taken after <see cref="LockSetAsync"/>, never before,
    /// so two submissions cannot wait on each other.
    /// </summary>
    public static Task LockReviewerAsync(NpgsqlConnection conn, long reviewerId, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('map-review-user:' || @reviewerId::text, 0))",
            new { reviewerId }, transaction: tx, cancellationToken: ct));

    /// <summary>
    /// SQL: the round of the set <paramref name="set"/> (an SQL expression) names: its newest version not uploaded by a
    /// collaborator, 0 without one. What a former owner uploaded before accepting a difficulty counts.
    /// </summary>
    public static string RoundSql(string set)
        => $"""
            (SELECT COALESCE(max(rv.version_no) FILTER (WHERE rv.uploader_id = rs.owner_id
                                                           OR NOT {Collaborators.EverAcceptedSql("rv.uploader_id", "rs.id", by: "rv.created_at")}),
                             max(rv.version_no), 0)
             FROM set_versions rv
             JOIN beatmapsets rs ON rs.id = rv.set_id
             WHERE rv.set_id = {set} AND rv.uploader_id IS NOT NULL)
            """;

    /// <summary>The set's round (<see cref="RoundSql"/>).</summary>
    public static Task<int> RoundAsync(NpgsqlConnection conn, long setId, NpgsqlTransaction? tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT {RoundSql("@setId")}", new { setId }, transaction: tx, cancellationToken: ct));

    /// <summary>The set's live difficulties (a file to serve), easiest first, checksums lowercase.</summary>
    public static async Task<List<MapReviewBeatmapWire>> LiveBeatmapsAsync(NpgsqlConnection conn, long setId, CancellationToken ct)
        => (await conn.QueryAsync<(long Id, string Version, string Checksum, long[]? Collaborators)>(new CommandDefinition(
                """
                SELECT b.id, b.version_name, lower(b.checksum_md5),
                       (SELECT array_agg(c.user_id ORDER BY c.id)
                        FROM beatmap_collaborators c
                        JOIN users u ON u.id = c.user_id
                        WHERE c.beatmap_id = b.id AND c.accepted_at IS NOT NULL AND c.ended_at IS NULL AND u.deleted_at IS NULL)
                FROM beatmaps b
                WHERE b.set_id = @setId AND b.filename IS NOT NULL
                ORDER BY b.difficulty_rating, b.id
                """,
                new { setId }, cancellationToken: ct)))
            .Select(b => new MapReviewBeatmapWire { Id = b.Id, Version = b.Version, Checksum = b.Checksum, Collaborators = b.Collaborators })
            .ToList();

    /// <summary>
    /// The SHA-256 of every top-level .osu file each stored version of the set carried, lowercase, newest version first,
    /// at most <see cref="MaxOsuHistory"/> (backlog 557). Every version counts, an admin stem cut included (it carries the
    /// previous version's files again under its own number), so a file kept from one version to the next is listed once
    /// for each.
    ///
    /// <para>
    /// The game knows the SHA-256 of each of its own .osu files, so this tells it that a local difficulty is an older
    /// upload left unedited without the server reading a single file: <c>beatmaps.checksum_md5</c> is rewritten by every
    /// upload, while a version's <c>version_files</c> rows are never changed or deleted by any code path. A .osu inside a
    /// folder is left out because the game's importer skips those (BeatmapImporter.createBeatmapDifficulties), so no
    /// local difficulty can carry one.
    /// </para>
    /// </summary>
    public static async Task<List<MapReviewOsuVersionWire>> OsuHistoryAsync(NpgsqlConnection conn, long setId, CancellationToken ct)
        => (await conn.QueryAsync<(int VersionNo, string Sha256)>(new CommandDefinition(
                """
                SELECT DISTINCT sv.version_no, encode(vf.sha256, 'hex') AS sha_hex
                FROM set_versions sv
                JOIN version_files vf ON vf.version_id = sv.id
                WHERE sv.set_id = @setId
                  AND vf.filename NOT LIKE '%/%'
                  AND lower(vf.filename) LIKE '%.osu'
                ORDER BY sv.version_no DESC, sha_hex
                LIMIT @limit
                """,
                new { setId, limit = MaxOsuHistory }, cancellationToken: ct)))
            .Select(v => new MapReviewOsuVersionWire { VersionNo = v.VersionNo, Sha256 = v.Sha256 })
            .ToList();

    /// <summary>A SHA-256 named in a route, 64 hex digits in either case; null when it is not one.</summary>
    public static byte[]? ParseSha256(string? hex)
    {
        if (hex is not { Length: 64 } || !hex.All(char.IsAsciiHexDigit))
            return null;

        return Convert.FromHexString(hex);
    }

    /// <summary>The difficulties a submission names, whatever set they are on.</summary>
    public static async Task<Dictionary<long, NamedBeatmap>> NamedBeatmapsAsync(
        NpgsqlConnection conn, long[] ids, NpgsqlTransaction tx, CancellationToken ct)
        => (await conn.QueryAsync<NamedBeatmap>(new CommandDefinition(
                """
                SELECT b.id AS Id, b.set_id AS SetId, b.filename IS NOT NULL AS Live, lower(b.checksum_md5) AS Checksum
                FROM beatmaps b
                WHERE b.id = ANY(@ids)
                """,
                new { ids }, transaction: tx, cancellationToken: ct)))
            .ToDictionary(b => b.Id);

    // ---- reads ----

    /// <summary>Aliases: <c>r</c> = map_reviews, <c>u</c> = its author.</summary>
    private const string listed_predicate = "r.deleted_at IS NULL AND NOT u.restricted";

    /// <summary>
    /// The reviews a set's listing shows, in order: live, by an author not restricted, with at least one live flag;
    /// the current round first with the caller's own first, then older rounds newest first; at most
    /// <see cref="MaxListedReviews"/>.
    /// </summary>
    public static async Task<long[]> ListedReviewIdsAsync(NpgsqlConnection conn, long setId, int round, long callerId, CancellationToken ct)
        => (await conn.QueryAsync<long>(new CommandDefinition(
            $"""
             SELECT r.id
             FROM map_reviews r
             JOIN users u ON u.id = r.reviewer_id
             WHERE r.set_id = @setId AND {listed_predicate}
               AND EXISTS (SELECT 1 FROM map_review_flags f WHERE f.review_id = r.id AND f.withdrawn_at IS NULL)
             ORDER BY (r.version_no = @round) DESC, (r.version_no = @round AND r.reviewer_id = @callerId) DESC,
                      r.version_no DESC, r.id DESC
             LIMIT @limit
             """,
            new { setId, round, callerId, limit = MaxListedReviews }, cancellationToken: ct))).ToArray();

    /// <summary>
    /// Reviews and their live flags in the wire shape, in the order of <paramref name="reviewIds"/>.
    /// <paramref name="round"/> decides <c>current</c>; <paramref name="ownerView"/> whether <c>hidden</c> is told;
    /// <paramref name="makerView"/> whether the flags carry the owner's answers as they stand, for the people making the
    /// map, or as they were last announced, for everyone else.
    /// </summary>
    public static async Task<List<MapReviewWire>> LoadAsync(
        NpgsqlConnection conn, long[] reviewIds, int round, bool ownerView, bool makerView, string urlBase, NpgsqlTransaction? tx,
        CancellationToken ct)
    {
        if (reviewIds.Length == 0)
            return [];

        var reviews = (await conn.QueryAsync<ReviewRow>(new CommandDefinition(
            """
            SELECT r.id AS Id, r.reviewer_id AS ReviewerId, r.version_no AS VersionNo, r.created_at AS CreatedAt,
                   r.updated_at AS UpdatedAt, r.hidden_at IS NOT NULL AS Hidden,
                   u.username::text AS Username, u.country_code::text AS CountryCode, u.avatar_key AS AvatarKey
            FROM map_reviews r
            JOIN users u ON u.id = r.reviewer_id
            WHERE r.id = ANY(@reviewIds)
            """,
            new { reviewIds }, transaction: tx, cancellationToken: ct))).ToDictionary(r => r.Id);

        string answer = makerView
            ? "f.status AS Status, f.resolution_note AS ResolutionNote, f.resolved_at AS ResolvedAt"
            : $"""
               {AnnouncedStatusSql} AS Status, f.announced_note AS ResolutionNote,
               CASE WHEN {AnnouncedStatusSql} <> 'open' THEN f.announced_at END AS ResolvedAt
               """;

        var flags = (await conn.QueryAsync<FlagRow>(new CommandDefinition(
            $"""
            SELECT f.id AS Id, f.review_id AS ReviewId, f.beatmap_id AS BeatmapId, f.kind AS Kind, f.severity AS Severity,
                   f.scope AS Scope, f.line_index AS LineIndex, f.line_count AS LineCount, f.unit_index AS UnitIndex,
                   f.part AS Part, f.boundary_index AS BoundaryIndex, f.line_text AS LineText, f.word_text AS WordText,
                   f.anchor_ms AS AnchorMs, f.word_start_ms AS WordStartMs, f.word_end_ms AS WordEndMs,
                   f.target_ms AS TargetMs, f.target_count AS TargetCount, f.target_split AS TargetSplit,
                   f.detail_text AS Text, {answer}, f.batch AS Batch, f.created_at AS CreatedAt,
                   f.setting_screen AS SettingScreen, f.setting_key AS SettingKey, f.setting_label AS SettingLabel,
                   COALESCE(f.beatmap_md5 <> lower(b.checksum_md5), false) AS Outdated
            FROM map_review_flags f
            LEFT JOIN beatmaps b ON b.id = f.beatmap_id
            WHERE f.review_id = ANY(@reviewIds) AND f.withdrawn_at IS NULL
            ORDER BY f.review_id, f.id
            """,
            new { reviewIds }, transaction: tx, cancellationToken: ct))).ToLookup(f => f.ReviewId);

        var wire = new List<MapReviewWire>(reviewIds.Length);

        foreach (long id in reviewIds)
        {
            if (!reviews.TryGetValue(id, out var r))
                continue;

            bool current = round > 0 && r.VersionNo == round;

            wire.Add(new MapReviewWire
            {
                Id = r.Id,
                VersionNo = r.VersionNo,
                Current = current,
                UserId = r.ReviewerId,
                User = UserWire.Compact(urlBase, r.ReviewerId, r.Username, r.CountryCode, r.AvatarKey),
                CreatedAt = r.CreatedAt,
                UpdatedAt = r.UpdatedAt,
                Hidden = ownerView && r.Hidden,
                Flags = flags[id].Select(f => toWire(f, current)).ToList(),
            });
        }

        return wire;
    }

    private static MapReviewFlagWire toWire(FlagRow f, bool current) => new()
    {
        Id = f.Id,
        BeatmapId = f.BeatmapId,
        Kind = f.Kind,
        Severity = f.Severity,
        Scope = f.Scope,
        LineIndex = f.LineIndex,
        LineCount = f.LineCount,
        UnitIndex = f.UnitIndex,
        Part = f.Part,
        BoundaryIndex = f.BoundaryIndex,
        LineText = f.LineText,
        WordText = f.WordText,
        AnchorMs = f.AnchorMs,
        WordStartMs = f.WordStartMs,
        WordEndMs = f.WordEndMs,
        TargetMs = f.TargetMs,
        TargetCount = f.TargetCount,
        TargetSplit = f.TargetSplit,
        Text = f.Text,
        Status = f.Status,
        ResolutionNote = f.ResolutionNote,
        ResolvedAt = f.ResolvedAt,
        Batch = f.Batch,
        CreatedAt = f.CreatedAt,
        SettingScreen = f.SettingScreen,
        SettingKey = f.SettingKey,
        SettingLabel = f.SettingLabel,
        Outdated = current && f.Outdated,
    };

    // ---- submit ----

    /// <summary>
    /// The caller's live review of the round, locked for the transaction, with what the caps and the batch
    /// numbering need; null when they have none.
    /// </summary>
    public static Task<LiveReview?> LiveReviewAsync(
        NpgsqlConnection conn, long setId, long reviewerId, int round, NpgsqlTransaction tx, CancellationToken ct)
        => conn.QuerySingleOrDefaultAsync<LiveReview?>(new CommandDefinition(
            """
            SELECT r.id AS Id,
                   (SELECT count(*)::int FROM map_review_flags f WHERE f.review_id = r.id AND f.withdrawn_at IS NULL) AS LiveFlags,
                   (SELECT count(*)::int FROM map_review_flags f WHERE f.review_id = r.id) AS FlagRows,
                   (SELECT COALESCE(max(f.batch), 0) FROM map_review_flags f WHERE f.review_id = r.id AND f.withdrawn_at IS NULL) AS LastBatch
            FROM map_reviews r
            WHERE r.set_id = @setId AND r.reviewer_id = @reviewerId AND r.version_no = @round AND r.deleted_at IS NULL
            FOR UPDATE OF r
            """,
            new { setId, reviewerId, round }, transaction: tx, cancellationToken: ct));

    /// <summary>How many reviews the caller has started of this round, deleted ones included.</summary>
    public static Task<int> ReviewsStartedAsync(NpgsqlConnection conn, long setId, long reviewerId, int round, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*)::int FROM map_reviews WHERE set_id = @setId AND reviewer_id = @reviewerId AND version_no = @round",
            new { setId, reviewerId, round }, transaction: tx, cancellationToken: ct));

    /// <summary>How many flags the caller has created in the last day, across every set, withdrawn ones included.</summary>
    public static Task<int> FlagsTodayAsync(NpgsqlConnection conn, long reviewerId, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            SELECT count(*)::int
            FROM map_review_flags f
            JOIN map_reviews r ON r.id = f.review_id
            WHERE r.reviewer_id = @reviewerId AND f.created_at > now() - interval '1 day'
            """,
            new { reviewerId }, transaction: tx, cancellationToken: ct));

    /// <summary>
    /// The time a submission's rows carry, read from the database clock once the submission holds its locks: the
    /// same instant for the review it opens and every flag it adds. Not <c>now()</c>, which is the transaction's
    /// START and can be long before the commit when the set's ingest lock was waited for, so a row stamped with it
    /// could become visible behind the owner's activity cursor (<see cref="ActivitySettle"/>). An answer to a flag is
    /// stamped the same way (<see cref="ResolveAsync"/>), since it can wait on its review's row lock.
    /// </summary>
    public static Task<DateTime> StampAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<DateTime>(new CommandDefinition("SELECT clock_timestamp()", transaction: tx, cancellationToken: ct));

    /// <param name="stamp">The submission's <see cref="StampAsync"/>.</param>
    public static Task<long> CreateReviewAsync(
        NpgsqlConnection conn, long setId, long reviewerId, int round, DateTime stamp, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            INSERT INTO map_reviews (set_id, reviewer_id, version_no, created_at, updated_at)
            VALUES (@setId, @reviewerId, @round, @stamp, @stamp)
            RETURNING id
            """,
            new { setId, reviewerId, round, stamp }, transaction: tx, cancellationToken: ct));

    /// <summary>
    /// The flags of a submission that the review does not hold yet: one with the same place, choices and detail as a live
    /// flag the owner has not answered is a repeat of it. The checksum is left out, since every flag of a round is on the
    /// same difficulty files. Flags alike within one submission are all kept, as they were sent.
    /// </summary>
    public static async Task<List<MapReviewFlagInput>> NotYetSentAsync(
        NpgsqlConnection conn, long reviewId, IReadOnlyList<MapReviewFlagInput?> flags, NpgsqlTransaction tx, CancellationToken ct)
    {
        var held = (await conn.QueryAsync<MapReviewFlagInput>(new CommandDefinition(
            """
            SELECT f.beatmap_id AS BeatmapId, f.kind AS Kind, f.severity AS Severity, f.scope AS Scope,
                   f.line_index AS LineIndex, f.line_count AS LineCount, f.unit_index AS UnitIndex, f.part AS Part,
                   f.boundary_index AS BoundaryIndex, f.line_text AS LineText, f.word_text AS WordText,
                   f.anchor_ms AS AnchorMs, f.word_start_ms AS WordStartMs, f.word_end_ms AS WordEndMs,
                   f.target_ms AS TargetMs, f.target_count AS TargetCount, f.target_split AS TargetSplit,
                   f.detail_text AS Text, f.setting_screen AS SettingScreen, f.setting_key AS SettingKey,
                   f.setting_label AS SettingLabel
            FROM map_review_flags f
            WHERE f.review_id = @reviewId AND f.withdrawn_at IS NULL AND f.status = 'open'
            """,
            new { reviewId }, transaction: tx, cancellationToken: ct))).Select(content).ToHashSet();

        return flags.Select(f => f!).Where(f => !held.Contains(content(f))).ToList();

        static object content(MapReviewFlagInput f) => new
        {
            f.BeatmapId,
            f.Kind,
            f.Severity,
            f.Scope,
            f.LineIndex,
            f.LineCount,
            f.UnitIndex,
            f.Part,
            f.BoundaryIndex,
            f.LineText,
            f.WordText,
            f.AnchorMs,
            f.WordStartMs,
            f.WordEndMs,
            f.TargetMs,
            f.TargetCount,
            f.TargetSplit,
            f.Text,
            f.SettingScreen,
            f.SettingKey,
            f.SettingLabel,
        };
    }

    /// <summary>
    /// Stores flags that passed <see cref="Refusal"/> and <see cref="DifficultyRefusal"/>, all in one batch, and
    /// touches the review. A whole-set or setting flag stores no difficulty and no checksum.
    /// </summary>
    /// <param name="stamp">The submission's <see cref="StampAsync"/>, which every flag of the batch carries.</param>
    public static async Task AddFlagsAsync(
        NpgsqlConnection conn, long reviewId, int batch, IReadOnlyList<MapReviewFlagInput> flags, DateTime stamp, NpgsqlTransaction tx,
        CancellationToken ct)
    {
        var rows = flags.Select(f => new
        {
            reviewId,
            batch,
            stamp,
            beatmapId = NamesNoDifficulty(f.Scope) ? null : f.BeatmapId,
            beatmapMd5 = NamesNoDifficulty(f.Scope) ? null : f.BeatmapMd5!.ToLowerInvariant(),
            kind = f.Kind,
            severity = f.Severity,
            scope = f.Scope,
            lineIndex = f.LineIndex,
            lineCount = f.LineCount,
            unitIndex = f.UnitIndex,
            part = f.Part,
            boundaryIndex = f.BoundaryIndex,
            lineText = f.LineText,
            wordText = f.WordText,
            anchorMs = f.AnchorMs,
            wordStartMs = f.WordStartMs,
            wordEndMs = f.WordEndMs,
            targetMs = f.TargetMs,
            targetCount = f.TargetCount,
            targetSplit = f.TargetSplit,
            text = f.Text,
            settingScreen = f.SettingScreen,
            settingKey = f.SettingKey,
            settingLabel = f.SettingLabel,
        });

        await conn.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO map_review_flags
                (review_id, batch, beatmap_id, beatmap_md5, kind, severity, scope, line_index, line_count, unit_index, part,
                 boundary_index, line_text, word_text, anchor_ms, word_start_ms, word_end_ms, target_ms, target_count,
                 target_split, detail_text, setting_screen, setting_key, setting_label, created_at)
            VALUES
                (@reviewId, @batch, @beatmapId, @beatmapMd5, @kind, @severity, @scope, @lineIndex, @lineCount, @unitIndex, @part,
                 @boundaryIndex, @lineText, @wordText, @anchorMs, @wordStartMs, @wordEndMs, @targetMs, @targetCount,
                 @targetSplit, @text, @settingScreen, @settingKey, @settingLabel, @stamp)
            """,
            rows, transaction: tx, cancellationToken: ct));

        await touchAsync(conn, reviewId, tx, ct);
    }

    /// <summary>Marks the review changed, on the clock rather than <c>now()</c>, so it is never earlier than a <see cref="StampAsync"/>.</summary>
    private static Task touchAsync(NpgsqlConnection conn, long reviewId, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteAsync(new CommandDefinition(
            "UPDATE map_reviews SET updated_at = clock_timestamp() WHERE id = @reviewId",
            new { reviewId }, transaction: tx, cancellationToken: ct));

    // ---- flags: withdraw and resolve ----

    /// <summary>
    /// A live flag of a listed review on this set, its review locked for the transaction; null when there is none.
    /// Whether the caller may act on it is the caller's decision from the returned ids.
    /// </summary>
    public static Task<FoundFlag?> FindFlagAsync(NpgsqlConnection conn, long setId, long flagId, NpgsqlTransaction tx, CancellationToken ct)
        => conn.QuerySingleOrDefaultAsync<FoundFlag?>(new CommandDefinition(
            $"""
             SELECT f.id AS Id, r.id AS ReviewId, r.reviewer_id AS ReviewerId, r.version_no AS VersionNo, f.status AS Status
             FROM map_review_flags f
             JOIN map_reviews r ON r.id = f.review_id
             JOIN users u ON u.id = r.reviewer_id
             WHERE f.id = @flagId AND r.set_id = @setId AND f.withdrawn_at IS NULL AND {listed_predicate}
             FOR UPDATE OF r, f
             """,
            new { setId, flagId }, transaction: tx, cancellationToken: ct));

    /// <summary>Withdraws the reviewer's own open flag (soft); permission and state are the WHERE.</summary>
    /// <returns>Whether a flag was withdrawn.</returns>
    public static async Task<bool> WithdrawAsync(NpgsqlConnection conn, FoundFlag flag, long reviewerId, NpgsqlTransaction tx, CancellationToken ct)
    {
        int changed = await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE map_review_flags f
            SET withdrawn_at = now()
            FROM map_reviews r
            WHERE f.id = @flagId AND r.id = f.review_id AND r.reviewer_id = @reviewerId
              AND f.withdrawn_at IS NULL AND f.status = 'open'
            """,
            new { flagId = flag.Id, reviewerId }, transaction: tx, cancellationToken: ct));

        if (changed > 0)
            await touchAsync(conn, flag.ReviewId, tx, ct);

        return changed > 0;
    }

    /// <summary>
    /// A sent flag as it would stand with the reviewer's new choices (backlog 584): kind, severity and detail from
    /// <paramref name="body"/>, and everything else (scope, place, snapshot, setting fields, difficulty) as stored. This
    /// is what <see cref="Refusal"/> judges, the same predicate a submitted flag meets, before <see cref="EditAsync"/>
    /// stores it. Null when the flag is gone.
    /// </summary>
    public static async Task<MapReviewFlagInput?> EditedFlagAsync(
        NpgsqlConnection conn, FoundFlag flag, MapReviewEditBody body, NpgsqlTransaction tx, CancellationToken ct)
    {
        var stored = await conn.QuerySingleOrDefaultAsync<FlagRow?>(new CommandDefinition(
            """
            SELECT f.id AS Id, f.beatmap_id AS BeatmapId, f.scope AS Scope, f.line_index AS LineIndex, f.line_count AS LineCount,
                   f.unit_index AS UnitIndex, f.part AS Part, f.boundary_index AS BoundaryIndex, f.line_text AS LineText,
                   f.word_text AS WordText, f.anchor_ms AS AnchorMs, f.word_start_ms AS WordStartMs, f.word_end_ms AS WordEndMs,
                   f.setting_screen AS SettingScreen, f.setting_key AS SettingKey, f.setting_label AS SettingLabel
            FROM map_review_flags f
            WHERE f.id = @flagId AND f.withdrawn_at IS NULL
            """,
            new { flagId = flag.Id }, transaction: tx, cancellationToken: ct));

        if (stored == null)
            return null;

        return new MapReviewFlagInput
        {
            BeatmapId = stored.BeatmapId,
            Kind = body.Kind,
            Severity = body.Severity,
            Scope = stored.Scope,
            LineIndex = stored.LineIndex,
            LineCount = stored.LineCount,
            UnitIndex = stored.UnitIndex,
            Part = stored.Part,
            BoundaryIndex = stored.BoundaryIndex,
            LineText = stored.LineText,
            WordText = stored.WordText,
            AnchorMs = stored.AnchorMs,
            WordStartMs = stored.WordStartMs,
            WordEndMs = stored.WordEndMs,
            TargetMs = body.TargetMs,
            TargetCount = body.TargetCount,
            TargetSplit = body.TargetSplit,
            Text = body.Text,
            SettingScreen = stored.SettingScreen,
            SettingKey = stored.SettingKey,
            SettingLabel = stored.SettingLabel,
        };
    }

    /// <summary>
    /// Stores the reviewer's new choices for their own open flag (backlog 584), one that passed <see cref="Refusal"/>
    /// as <see cref="EditedFlagAsync"/> built it: kind, severity and the detail, and nothing else. Permission and state
    /// are the WHERE, as a withdrawal's are. The flag keeps its batch and time, so the owner's activity feed does not
    /// announce it again.
    /// </summary>
    /// <returns>Whether the flag was changed.</returns>
    public static async Task<bool> EditAsync(
        NpgsqlConnection conn, FoundFlag flag, long reviewerId, MapReviewFlagInput edited, NpgsqlTransaction tx, CancellationToken ct)
    {
        int changed = await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE map_review_flags f
            SET kind = @kind, severity = @severity, target_ms = @targetMs, target_count = @targetCount,
                target_split = @targetSplit, detail_text = @text
            FROM map_reviews r
            WHERE f.id = @flagId AND r.id = f.review_id AND r.reviewer_id = @reviewerId
              AND f.withdrawn_at IS NULL AND f.status = 'open'
            """,
            new
            {
                flagId = flag.Id,
                reviewerId,
                kind = edited.Kind,
                severity = edited.Severity,
                targetMs = edited.TargetMs,
                targetCount = edited.TargetCount,
                targetSplit = edited.TargetSplit,
                text = edited.Text,
            },
            transaction: tx, cancellationToken: ct));

        if (changed > 0)
            await touchAsync(conn, flag.ReviewId, tx, ct);

        return changed > 0;
    }

    /// <summary>
    /// The owner's answer to a flag: fixed, won't fix with its reason, or open again (which clears the answer).
    /// Permission is the WHERE: the set's owner, on a live flag.
    ///
    /// <para>
    /// <c>answered_at</c> (072) moves to <paramref name="stamp"/> only when the status or the reason actually changes,
    /// reopening included; the same answer sent again leaves it, so the reviewer is not told twice. The reviewer sees it
    /// and hears of it when it is announced: <see cref="AnnounceAnswersAsync"/>, <see cref="AnnounceWontFixAsync"/>.
    /// </para>
    /// </summary>
    /// <param name="stamp">
    /// The answer's <see cref="StampAsync"/>, taken once the flag's row lock is held (<see cref="FindFlagAsync"/>): the
    /// lock can be waited for behind a submission or another answer to the same review, so <c>now()</c> could fall
    /// behind the reviewer's activity cursor.
    /// </param>
    /// <returns>Whether the flag was answered.</returns>
    public static async Task<bool> ResolveAsync(
        NpgsqlConnection conn, FoundFlag flag, long setId, long ownerId, string status, string? note, DateTime stamp, NpgsqlTransaction tx,
        CancellationToken ct)
    {
        bool open = status == StatusOpen;

        // SET reads the row as it was, so the comparison is against the earlier answer.
        int changed = await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE map_review_flags f
            SET status = @status,
                resolution_note = @note,
                resolved_at = CASE WHEN @open THEN NULL ELSE @stamp END,
                resolved_by = CASE WHEN @open THEN NULL ELSE @ownerId END,
                answered_at = CASE WHEN f.status IS DISTINCT FROM @status OR f.resolution_note IS DISTINCT FROM @note
                                   THEN @stamp ELSE f.answered_at END
            FROM map_reviews r
            JOIN beatmapsets s ON s.id = r.set_id
            WHERE f.id = @flagId AND r.id = f.review_id AND r.set_id = @setId AND s.owner_id = @ownerId
              AND f.withdrawn_at IS NULL
            """,
            new { flagId = flag.Id, setId, ownerId, status, note = status == StatusWontFix ? note : null, open, stamp },
            transaction: tx, cancellationToken: ct));

        if (changed > 0)
            await touchAsync(conn, flag.ReviewId, tx, ct);

        return changed > 0;
    }

    /// <summary>
    /// SQL: the status of a flag <c>f</c> to everyone who is not making the map: the owner's answer as it was last
    /// announced (106), open before a first one is. Its won't fix reason is <c>f.announced_note</c>.
    /// </summary>
    public const string AnnouncedStatusSql = $"COALESCE(f.announced_status, '{StatusOpen}')";

    /// <summary>
    /// SQL: what announcing the answer a flag <c>f</c> holds sets, at <c>@stamp</c>.
    /// </summary>
    private const string announce_set = "announced_at = @stamp, announced_status = f.status, announced_note = f.resolution_note";

    /// <summary>
    /// A flag <c>f</c> holding an answer its reviewer has not been told of: never announced, or changed since. One
    /// answered and taken back to open before it was ever announced has nothing to tell.
    /// </summary>
    private const string unannounced_predicate =
        "f.withdrawn_at IS NULL AND f.answered_at IS NOT NULL AND (f.announced_at IS NULL AND f.status <> 'open' OR f.answered_at > f.announced_at)";

    /// <summary>
    /// Announces the owner's answers to the set's reviews (077): called by the upload of a new version, so a reviewer
    /// is told (<see cref="ActivityAsync"/>), and sees the flags answered, when the map with the fixes in it is there to
    /// open, not while the owner is still marking flags. No answer can slip in behind it: one is given under a lock on the
    /// set's row that the upload holds by now, so it comes before the upload or waits for the next.
    /// </summary>
    /// <param name="beatmapIds">
    /// The difficulties a collaborator's upload changed, whose answers alone are announced. Null announces all.
    /// </param>
    /// <remarks>
    /// The time is read after the flags' rows are locked (<see cref="StampAsync"/>), for the reason a submission's is.
    /// </remarks>
    /// <returns>The reviews whose answers were announced, each for the caller to record (<see cref="MapReviewChanges.RecordAsync"/>).</returns>
    public static async Task<long[]> AnnounceAnswersAsync(NpgsqlConnection conn, long setId, NpgsqlTransaction tx, CancellationToken ct, long[]? beatmapIds = null)
    {
        var flags = (await conn.QueryAsync<(long Id, long ReviewId)>(new CommandDefinition(
            $"""
             SELECT f.id, r.id
             FROM map_review_flags f
             JOIN map_reviews r ON r.id = f.review_id
             WHERE r.set_id = @setId AND {unannounced_predicate}
               AND (@beatmapIds::bigint[] IS NULL OR f.beatmap_id = ANY(@beatmapIds))
             ORDER BY r.id, f.id
             FOR UPDATE OF r, f
             """,
            new { setId, beatmapIds }, transaction: tx, cancellationToken: ct))).ToArray();

        if (flags.Length == 0)
            return [];

        DateTime stamp = await StampAsync(conn, tx, ct);
        await conn.ExecuteAsync(new CommandDefinition(
            $"UPDATE map_review_flags f SET {announce_set} WHERE f.id = ANY(@flags)",
            new { stamp, flags = flags.Select(f => f.Id).ToArray() }, transaction: tx, cancellationToken: ct));

        return flags.Select(f => f.ReviewId).Distinct().ToArray();
    }

    /// <summary>
    /// Announces a review's answers at once when every flag it has is won't fix: the owner is changing nothing for it, so
    /// there may never be an upload for <see cref="AnnounceAnswersAsync"/> to tell the reviewer with. An answer can make
    /// that true, and so can the reviewer withdrawing the last other flag.
    /// </summary>
    /// <param name="stamp">The answer's or the withdrawal's <see cref="StampAsync"/>.</param>
    public static Task AnnounceWontFixAsync(NpgsqlConnection conn, long reviewId, DateTime stamp, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteAsync(new CommandDefinition(
            $"""
             UPDATE map_review_flags f
             SET {announce_set}
             WHERE f.review_id = @reviewId AND {unannounced_predicate}
               AND NOT EXISTS (
                   SELECT 1 FROM map_review_flags other
                   WHERE other.review_id = @reviewId AND other.withdrawn_at IS NULL AND other.status <> '{StatusWontFix}')
             """,
            new { reviewId, stamp }, transaction: tx, cancellationToken: ct));

    // ---- reviews: hide and delete ----

    /// <summary>A live review of this set, locked for the transaction, with whether any of its flags is answered.</summary>
    public static Task<FoundReview?> FindReviewAsync(NpgsqlConnection conn, long setId, long reviewId, NpgsqlTransaction tx, CancellationToken ct)
        => conn.QuerySingleOrDefaultAsync<FoundReview?>(new CommandDefinition(
            """
            SELECT r.id AS Id, r.reviewer_id AS ReviewerId, u.restricted AS AuthorRestricted,
                   EXISTS (SELECT 1 FROM map_review_flags f WHERE f.review_id = r.id AND f.status <> 'open') AS Answered
            FROM map_reviews r
            JOIN users u ON u.id = r.reviewer_id
            WHERE r.id = @reviewId AND r.set_id = @setId AND r.deleted_at IS NULL
            FOR UPDATE OF r
            """,
            new { setId, reviewId }, transaction: tx, cancellationToken: ct));

    /// <summary>The owner hides a review from their tray, or shows it again. Permission is the WHERE.</summary>
    /// <returns>Whether the review was changed.</returns>
    public static async Task<bool> HideAsync(
        NpgsqlConnection conn, long setId, long reviewId, long ownerId, bool hidden, NpgsqlTransaction tx, CancellationToken ct)
        => await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE map_reviews r
            SET hidden_at = CASE WHEN @hidden THEN COALESCE(r.hidden_at, now()) ELSE NULL END
            FROM beatmapsets s
            WHERE r.id = @reviewId AND r.set_id = @setId AND s.id = r.set_id AND s.owner_id = @ownerId
              AND r.deleted_at IS NULL
            """,
            new { setId, reviewId, ownerId, hidden }, transaction: tx, cancellationToken: ct)) > 0;

    /// <summary>
    /// Soft-deletes a review. Permission and state are the WHERE: its author while none of its flags is answered,
    /// or a moderator (<paramref name="moderator"/>) always.
    /// </summary>
    /// <returns>Whether the review was deleted.</returns>
    public static async Task<bool> DeleteAsync(
        NpgsqlConnection conn, long setId, long reviewId, long actorId, bool moderator, NpgsqlTransaction tx, CancellationToken ct)
        => await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE map_reviews r
            SET deleted_at = now(), deleted_by = @actorId
            WHERE r.id = @reviewId AND r.set_id = @setId AND r.deleted_at IS NULL
              AND (@moderator
                   OR (r.reviewer_id = @actorId
                       AND NOT EXISTS (SELECT 1 FROM map_review_flags f WHERE f.review_id = r.id AND f.status <> 'open')))
            """,
            new { setId, reviewId, actorId, moderator }, transaction: tx, cancellationToken: ct)) > 0;

    // ---- the owner's activity feed (backlog 556) ----

    /// <summary>
    /// Reads the cursor the game sends back as <c>since</c>, an ISO-8601 time; null when it is absent or unreadable.
    /// The feed treats null as "start from now" rather than refusing, so a game holding a damaged cursor recovers
    /// with its next answer instead of failing every few minutes.
    /// </summary>
    public static DateTime? ParseActivityCursor(string? since)
        => DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;

    /// <summary>
    /// A cursor as the feed sends it: UTC to the microsecond, the database's own precision, so it reads back as
    /// exactly the instant it was written from.
    /// </summary>
    public static string FormatActivityCursor(DateTime utc)
        => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString(@"yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'ffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// The review activity on the sets <paramref name="userId"/> owns after <paramref name="since"/>, oldest first,
    /// and with <paramref name="answers"/> the owners' answers to the reviews they wrote, which their game turns into
    /// notifications (<c>GET /api/v2/me/map-review-activity</c>).
    ///
    /// <para>
    /// One item per review: <see cref="ActivityReview"/> when the review was started after the cursor (its live
    /// flags counted), <see cref="ActivityFlags"/> when flags were added after the cursor to a review started before
    /// it (those flags counted). Withdrawn flags never count, and a review that has none left in the window is not an
    /// item. Left out entirely: deleted reviews, reviews the owner has hidden from their tray (they asked not to see
    /// it, so its later flags are not pushed at them either), reviews by a restricted author (the listing's
    /// delisting), deleted sets (which the owner can no longer open) and any review by the owner themself.
    /// </para>
    ///
    /// <para>
    /// With <paramref name="answers"/> (backlog 572), also one <see cref="ActivityAnswers"/> item per review of the
    /// caller's whose flags the set's owner answered, once the answers are announced (<c>announced_at</c>, 077: with the
    /// next upload that carries them, or at once when the whole review is won't fix) after the cursor: each such flag is
    /// counted once, by the answer last announced (fixed, won't fix, or open again after an announced one). Withdrawn flags never
    /// count. Left out entirely: deleted reviews, the caller's reviews while they are restricted (the same delisting,
    /// which also stops their owner answering), sets no longer published (deleted, or taken back to the owner alone,
    /// which the reviewer can no longer open) and sets whose owner is restricted. A review the owner hid from their
    /// tray still counts: hiding is the owner's own view, and the reviewer is never told of it.
    /// </para>
    ///
    /// <para>
    /// With <paramref name="uploads"/>, also one <see cref="ActivityUpload"/> item per map and uploader for versions others
    /// uploaded after the cursor, of maps the caller owns or had accepted a difficulty of by then. Left out: restricted or
    /// deleted uploaders, and the sets answers are left out for.
    /// </para>
    ///
    /// <para>
    /// With <paramref name="invites"/>, also one <see cref="ActivityInvite"/> item per invite of the caller's that can still
    /// be accepted, on published maps whose owner is not restricted.
    /// </para>
    ///
    /// <para>
    /// The window ends <see cref="ActivitySettle"/> before the database clock and the answer carries the cursor for
    /// the next ask: the window's end, or, when more than <see cref="MaxActivitySubmissions"/> submissions (and
    /// answers to flags and uploaded versions, counted alike) fall in it, the time of the last one sent, with
    /// <c>more</c> set so the game asks again from there. Without a cursor (or with one that cannot be read, or that lies
    /// in the future) there are no items, only a cursor from now, so a game's first ask never floods its player with old
    /// reviews unless it chooses to send an early cursor. Without <paramref name="answers"/>,
    /// <paramref name="uploads"/> and <paramref name="invites"/> the answer is exactly what it was before their items existed.
    /// </para>
    /// </summary>
    public static async Task<MapReviewActivityWire> ActivityAsync(
        NpgsqlConnection conn, long userId, DateTime? since, bool answers, bool uploads, bool invites, CancellationToken ct)
    {
        DateTime now = DateTime.SpecifyKind(
            await conn.ExecuteScalarAsync<DateTime>(new CommandDefinition("SELECT now()", cancellationToken: ct)), DateTimeKind.Utc);
        DateTime until = now - ActivitySettle;

        if (since is not { } after || after > now)
            return new MapReviewActivityWire { Cursor = FormatActivityCursor(until) };

        // Only a clock stepping back puts a cursor inside the settle margin: nothing yet, and the cursor stays where
        // it was rather than moving back over what was already sent.
        if (after >= until)
            return new MapReviewActivityWire { Cursor = FormatActivityCursor(after) };

        // One row per submission: a submission is one batch of one review, all stamped alike, and the live flags of a
        // (review, batch) are always one submission's (a batch number is reused only once every flag that carried it
        // is withdrawn). The extra row says whether there is more.
        var submissions = (await conn.QueryAsync<ActivitySubmissionRow>(new CommandDefinition(
            $"""
             SELECT r.id AS ReviewId, f.batch AS Batch, max(f.created_at) AS StampedAt, count(*)::int AS Flags,
                    r.created_at AS ReviewCreatedAt, r.set_id AS SetId,
                    {MetadataDisplay.RomanizedSql("s", "artist")} AS Artist, {MetadataDisplay.RomanizedSql("s", "title")} AS Title,
                    r.reviewer_id AS ReviewerId, u.username::text AS Username
             FROM map_review_flags f
             JOIN map_reviews r ON r.id = f.review_id
             JOIN beatmapsets s ON s.id = r.set_id
             JOIN users u ON u.id = r.reviewer_id
             WHERE f.withdrawn_at IS NULL AND f.created_at > @after AND f.created_at <= @until
               AND s.owner_id = @ownerId AND s.status <> 'deleted' AND r.reviewer_id <> @ownerId
               AND r.hidden_at IS NULL AND {listed_predicate}
             GROUP BY r.id, f.batch, s.id, u.id
             ORDER BY StampedAt, r.id, f.batch
             LIMIT @take
             """,
            new { ownerId = userId, after, until, take = MaxActivitySubmissions + 1 }, cancellationToken: ct))).ToList();

        // One row per announced flag of the caller's own reviews. A flag carries only the time it was last announced, so
        // it is in at most one window, counted as the answer announced then.
        List<ActivityAnswerRow> answered = !answers
            ? []
            : (await conn.QueryAsync<ActivityAnswerRow>(new CommandDefinition(
                $"""
                 SELECT r.id AS ReviewId, f.id AS FlagId, f.announced_at AS StampedAt, {AnnouncedStatusSql} AS Status,
                        r.set_id AS SetId,
                        {MetadataDisplay.RomanizedSql("s", "artist")} AS Artist, {MetadataDisplay.RomanizedSql("s", "title")} AS Title,
                        s.owner_id AS OwnerId, o.username::text AS OwnerUsername
                 FROM map_review_flags f
                 JOIN map_reviews r ON r.id = f.review_id
                 JOIN beatmapsets s ON s.id = r.set_id
                 JOIN users o ON o.id = s.owner_id
                 JOIN users u ON u.id = r.reviewer_id
                 WHERE f.withdrawn_at IS NULL AND f.announced_at > @after AND f.announced_at <= @until
                   AND r.reviewer_id = @reviewerId AND s.owner_id <> @reviewerId
                   AND s.status IN {BeatmapsetEndpoints.PublishedSql} AND NOT o.restricted AND {listed_predicate}
                 ORDER BY StampedAt, f.id
                 LIMIT @take
                 """,
                new { reviewerId = userId, after, until, take = MaxActivitySubmissions + 1 }, cancellationToken: ct))).ToList();

        // One row per uploaded version, whose only time is when it went live, so it is in at most one window.
        List<ActivityUploadRow> uploaded = !uploads
            ? []
            : (await conn.QueryAsync<ActivityUploadRow>(new CommandDefinition(
                $"""
                 SELECT v.published_at AS StampedAt, v.set_id AS SetId, s.artist AS Artist, s.title AS Title,
                        v.uploader_id AS UploaderId, u.username::text AS UploaderUsername
                 FROM (
                     SELECT id AS set_id, '-infinity'::timestamptz AS joined_at FROM beatmapsets WHERE owner_id = @userId
                     UNION ALL
                     SELECT b.set_id, min(c.accepted_at)
                     FROM beatmap_collaborators c
                     JOIN beatmaps b ON b.id = c.beatmap_id
                     WHERE c.user_id = @userId AND c.accepted_at IS NOT NULL AND c.ended_at IS NULL
                     GROUP BY b.set_id
                 ) mine
                 JOIN set_versions v ON v.set_id = mine.set_id AND v.published_at > mine.joined_at
                 JOIN beatmapsets s ON s.id = v.set_id
                 JOIN users o ON o.id = s.owner_id
                 JOIN users u ON u.id = v.uploader_id
                 WHERE v.published_at > @after AND v.published_at <= @until
                   AND v.uploader_id <> @userId AND NOT u.restricted AND u.deleted_at IS NULL
                   AND s.status IN {BeatmapsetEndpoints.PublishedSql} AND NOT o.restricted
                 ORDER BY StampedAt, v.id
                 LIMIT @take
                 """,
                new { userId, after, until, take = MaxActivitySubmissions + 1 }, cancellationToken: ct))).ToList();

        List<ActivityInviteRow> invited = !invites
            ? []
            : (await conn.QueryAsync<ActivityInviteRow>(new CommandDefinition(
                $"""
                 SELECT c.invited_at AS StampedAt, b.set_id AS SetId, s.artist AS Artist, s.title AS Title,
                        b.id AS BeatmapId, b.version_name AS Difficulty, s.owner_id AS OwnerId, o.username::text AS OwnerUsername
                 FROM beatmap_collaborators c
                 JOIN beatmaps b ON b.id = c.beatmap_id
                 JOIN beatmapsets s ON s.id = b.set_id
                 JOIN users o ON o.id = s.owner_id
                 WHERE c.user_id = @userId AND c.accepted_at IS NULL AND c.invited_at > @after AND c.invited_at <= @until
                   AND b.filename IS NOT NULL AND s.status IN {BeatmapsetEndpoints.PublishedSql} AND NOT o.restricted
                 ORDER BY StampedAt, c.id
                 LIMIT @take
                 """,
                new { userId, after, until, take = MaxActivitySubmissions + 1 }, cancellationToken: ct))).ToList();

        // All of them, oldest first, as one stream: the top of each list holds the top of all. The sort is stable, so
        // without an opt-in this is the submissions exactly as the query ordered them.
        var units = submissions.Select(s => new ActivityUnit(s.StampedAt, s, null))
                               .Concat(answered.Select(a => new ActivityUnit(a.StampedAt, null, a)))
                               .Concat(uploaded.Select(v => new ActivityUnit(v.StampedAt, null, null, v)))
                               .Concat(invited.Select(i => new ActivityUnit(i.StampedAt, null, null, null, i)))
                               .OrderBy(u => u.StampedAt)
                               .Take(MaxActivitySubmissions + 1)
                               .ToList();

        bool more = units.Count > MaxActivitySubmissions;
        var page = units;

        if (more)
        {
            // The answer ends before the first submission it leaves out, and every submission stamped at that same
            // instant goes to the next answer with it, since a cursor cannot fall between them. Only if more than a
            // whole answer's worth share one microsecond (no player can submit that fast) is the answer sent anyway,
            // losing the rest of that microsecond.
            DateTime next = units[MaxActivitySubmissions].StampedAt;
            page = units.Take(MaxActivitySubmissions).Where(u => u.StampedAt < next).ToList();

            if (page.Count == 0)
                page = units.Take(MaxActivitySubmissions).ToList();
        }

        // GroupBy keeps the order in which each review or uploader first appears, so items stay oldest first. A review is
        // never both the caller's own and on a set they own, but the key keeps the kinds apart regardless.
        var items = page.GroupBy(u => (u.Submission?.ReviewId, u.Answer?.ReviewId, u.Upload?.SetId, u.Upload?.UploaderId, u.Invite?.BeatmapId)).Select(object (g) =>
        {
            if (g.First().Invite is { } invite)
            {
                return new MapInviteItemWire
                {
                    Kind = ActivityInvite,
                    SetId = invite.SetId,
                    Artist = invite.Artist,
                    Title = invite.Title,
                    BeatmapId = invite.BeatmapId,
                    Difficulty = invite.Difficulty,
                    OwnerId = invite.OwnerId,
                    OwnerUsername = invite.OwnerUsername,
                    At = new DateTimeOffset(utc(invite.StampedAt)),
                };
            }

            if (g.Last().Upload is { } newest)
            {
                return new MapUploadItemWire
                {
                    Kind = ActivityUpload,
                    SetId = newest.SetId,
                    Artist = newest.Artist,
                    Title = newest.Title,
                    UploaderId = newest.UploaderId,
                    UploaderUsername = newest.UploaderUsername,
                    At = new DateTimeOffset(utc(newest.StampedAt)),
                };
            }

            if (g.First().Answer is { } answer)
            {
                return new MapReviewAnswerItemWire
                {
                    Kind = ActivityAnswers,
                    SetId = answer.SetId,
                    Artist = answer.Artist,
                    Title = answer.Title,
                    ReviewId = answer.ReviewId,
                    OwnerId = answer.OwnerId,
                    OwnerUsername = answer.OwnerUsername,
                    Fixed = g.Count(u => u.Answer!.Status == StatusFixed),
                    WontFix = g.Count(u => u.Answer!.Status == StatusWontFix),
                    Reopened = g.Count(u => u.Answer!.Status == StatusOpen),
                    At = new DateTimeOffset(utc(g.Max(u => u.StampedAt))),
                };
            }

            var first = g.First().Submission!;

            return new MapReviewActivityItemWire
            {
                Kind = utc(first.ReviewCreatedAt) > after ? ActivityReview : ActivityFlags,
                SetId = first.SetId,
                Artist = first.Artist,
                Title = first.Title,
                ReviewId = first.ReviewId,
                ReviewerId = first.ReviewerId,
                ReviewerUsername = first.Username,
                Flags = g.Sum(u => u.Submission!.Flags),
                At = new DateTimeOffset(utc(g.Max(u => u.StampedAt))),
            };
        }).ToList();

        return new MapReviewActivityWire
        {
            Cursor = FormatActivityCursor(more ? page[^1].StampedAt : until),
            More = more,
            Items = items,
        };

        static DateTime utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    // ---- rows ----

    /// <summary>One submission in the owner's activity window (<see cref="ActivityAsync"/>).</summary>
    private sealed class ActivitySubmissionRow
    {
        public long ReviewId { get; set; }
        public int Batch { get; set; }
        public DateTime StampedAt { get; set; }
        public int Flags { get; set; }
        public DateTime ReviewCreatedAt { get; set; }
        public long SetId { get; set; }
        public string Artist { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public long ReviewerId { get; set; }
        public string Username { get; set; } = string.Empty;
    }

    /// <summary>One answered flag of the reviewer's in their activity window (<see cref="ActivityAsync"/>).</summary>
    private sealed class ActivityAnswerRow
    {
        public long ReviewId { get; set; }
        public long FlagId { get; set; }
        public DateTime StampedAt { get; set; }
        public string Status { get; set; } = string.Empty;
        public long SetId { get; set; }
        public string Artist { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public long OwnerId { get; set; }
        public string OwnerUsername { get; set; } = string.Empty;
    }

    /// <summary>One version somebody else uploaded in the activity window (<see cref="ActivityAsync"/>).</summary>
    private sealed class ActivityUploadRow
    {
        public DateTime StampedAt { get; set; }
        public long SetId { get; set; }
        public string Artist { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public long UploaderId { get; set; }
        public string UploaderUsername { get; set; } = string.Empty;
    }

    /// <summary>One open invite of the caller's in the activity window (<see cref="ActivityAsync"/>).</summary>
    private sealed class ActivityInviteRow
    {
        public DateTime StampedAt { get; set; }
        public long SetId { get; set; }
        public string Artist { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public long BeatmapId { get; set; }
        public string Difficulty { get; set; } = string.Empty;
        public long OwnerId { get; set; }
        public string OwnerUsername { get; set; } = string.Empty;
    }

    /// <summary>A submission, an answered flag, an uploaded version or an invite, the feed's unit of paging (<see cref="ActivityAsync"/>).</summary>
    private sealed record ActivityUnit(DateTime StampedAt, ActivitySubmissionRow? Submission, ActivityAnswerRow? Answer, ActivityUploadRow? Upload = null, ActivityInviteRow? Invite = null);

    private sealed class ReviewRow
    {
        public long Id { get; set; }
        public long ReviewerId { get; set; }
        public int VersionNo { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public bool Hidden { get; set; }
        public string Username { get; set; } = string.Empty;
        public string CountryCode { get; set; } = "XX";
        public string? AvatarKey { get; set; }
    }

    private sealed class FlagRow
    {
        public long Id { get; set; }
        public long ReviewId { get; set; }
        public long? BeatmapId { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Severity { get; set; } = string.Empty;
        public string Scope { get; set; } = string.Empty;
        public int? LineIndex { get; set; }
        public int? LineCount { get; set; }
        public int? UnitIndex { get; set; }
        public string? Part { get; set; }
        public int? BoundaryIndex { get; set; }
        public string? LineText { get; set; }
        public string? WordText { get; set; }
        public double? AnchorMs { get; set; }
        public double? WordStartMs { get; set; }
        public double? WordEndMs { get; set; }
        public double? TargetMs { get; set; }
        public int? TargetCount { get; set; }
        public string? TargetSplit { get; set; }
        public string? Text { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? ResolutionNote { get; set; }
        public DateTime? ResolvedAt { get; set; }
        public int Batch { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? SettingScreen { get; set; }
        public string? SettingKey { get; set; }
        public string? SettingLabel { get; set; }
        public bool Outdated { get; set; }
    }
}

/// <summary>The moderation audit for a review deletion.</summary>
public static class ReviewModeration
{
    /// <summary>
    /// Writes the audit row for a moderator removing somebody else's review. Callers pass the soft delete's
    /// transaction, so the removal and its record commit together or not at all.
    /// </summary>
    public static Task RecordAsync(NpgsqlConnection conn, long actorId, long setId, long reviewId, NpgsqlTransaction tx, CancellationToken ct)
        => conn.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO moderation_actions (actor_id, set_id, action, note)
            VALUES (@actorId, @setId, 'review_delete', @note)
            """,
            new { actorId, setId, note = $"review {reviewId}" }, transaction: tx, cancellationToken: ct));
}

/// <summary>The set a review route acts on.</summary>
/// <param name="Status">The stored status, never the wire string.</param>
public sealed record MapReviewSet(long Id, long OwnerId, string Status);

/// <summary>A difficulty a submission names (<see cref="MapReviews.NamedBeatmapsAsync"/>).</summary>
public sealed record NamedBeatmap(long Id, long SetId, bool Live, string Checksum);

/// <summary>The caller's live review of the round (<see cref="MapReviews.LiveReviewAsync"/>).</summary>
/// <param name="LastBatch">The highest batch among its live flags, 0 when it has none.</param>
public sealed record LiveReview(long Id, int LiveFlags, int FlagRows, int LastBatch);

/// <summary>A live flag and its review (<see cref="MapReviews.FindFlagAsync"/>).</summary>
public sealed record FoundFlag(long Id, long ReviewId, long ReviewerId, int VersionNo, string Status);

/// <summary>A live review (<see cref="MapReviews.FindReviewAsync"/>).</summary>
/// <param name="Answered">Whether the owner has answered any of its flags.</param>
public sealed record FoundReview(long Id, long ReviewerId, bool AuthorRestricted, bool Answered);
