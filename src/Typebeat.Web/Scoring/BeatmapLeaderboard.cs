namespace Typebeat.Web.Scoring;

/// <summary>
/// The one definition of a BEATMAP LEADERBOARD: which plays are on a map's board, which single play
/// represents a player there, and in what order the board reads. Every surface that shows, counts or
/// positions a board row builds its SQL out of the fragments here (the game client's board in
/// <c>Endpoints/ScoreEndpoints</c>, the set page's board in <c>Pages/Beatmapsets/Set</c>, and the
/// profile's first places in <c>Pages/Users/Profile</c>), so no two of them can drift apart over a
/// tie-break or a visibility rule.
///
/// <para>The rules, all of them:</para>
/// <list type="bullet">
/// <item>A play is ON a board when it PASSED and its stored <c>ranked</c> flag matches the board:
/// every map serves a ranked board and an unranked one (the latter is where non-default rates and
/// unranked mods land), and a row never crosses between them (<see cref="PlayQualifies"/>).</item>
/// <item>...and its player is LISTED: a RESTRICTED account's plays are on no board, ranked or
/// unranked (<see cref="PlayerListed"/>; <see cref="OnBoard"/> is the two together). This is
/// decided at READ time from <c>users.restricted</c>, never stored on the score rows, so restricting
/// someone takes every one of their rows off every board at once (each board re-reads it; a cached
/// copy, such as the game client's memoised slice, ages out on its own short TTL), and unrestricting puts them
/// back as they were, with nothing to recompute. It moves every surface built from these fragments
/// together: the boards themselves, their participant counts, the caller's own position and the
/// standing a submit reports (nobody is counted behind a restricted row), and first places (the
/// best LISTED player on a map holds its #1). Deleted accounts are NOT delisted: account deletion
/// anonymises the row (<c>deleted_{id}</c>, 007_account_settings.sql) and deliberately keeps its
/// scores, so they stay on the boards under that name.</item>
/// <item>WHICH board a map serves is decided by its set's CURRENT status, re-read per request, never
/// trusted from the stored flags: 'ranked' and 'loved' sets serve the ranked board, 'pending' and
/// 'unranked' sets serve the unranked one, and anything else (hidden, wip, removed) serves no board
/// at all (<see cref="BoardFor"/>, which the game client's board and a play's reported standing read;
/// the set page picks its board from its tab and decides what it renders instead on its own).
/// A loved set's board is ranked but earns no pp: its plays store ranked with pp 0, and the game's
/// board sends no pp for any of its rows. First places stay confined to 'ranked' sets
/// (<see cref="FirstPlacesOfUserSql"/>), as do the pp and ranked-score rankings.</item>
/// <item>A MAP TAKEN DOWN WHILE IT WAS RANKED has no board, but the plays on it still count for their
/// players: the totals, first places and lists of a player's plays read <c>beatmapsets.scoring_status</c>
/// (104_plays_outlive_takedowns.sql), which stays what it was at the takedown, never <c>status</c>.</item>
/// <item>A DIFFICULTY THE MAPPER HAS TAKEN OUT of its set has no board, and no play on it counts anywhere
/// (<see cref="Live"/>), whenever it was made. Decided at read time as well: the rows stay as they are, and
/// count again if a later upload brings the difficulty back.</item>
/// <item>A player is represented by their BEST play on the board, one row each
/// (<c>DISTINCT ON (user_id)</c> in <see cref="Order"/>).</item>
/// <item>The board sorts by total score descending, and a tie is broken by the EARLIER submission
/// (lower score id): there is therefore exactly one rank-1 row per map (<see cref="Order"/>,
/// <see cref="Outranks"/>).</item>
/// </list>
///
/// <para>
/// WHICH FRAGMENT TO USE. A query that reads OTHER players' rows (a board, a count of one, a
/// position on one, first places) uses <see cref="OnBoard"/>, which carries the listing rule with
/// it, so a new board cannot forget it. A query already pinned to ONE player whose surface is
/// itself gated on that player being visible (the profile's sections and grade counts, the
/// statistics the user payload carries, all of which 404 for a restricted account) uses
/// <see cref="PlayQualifies"/> alone: the account check there is the gate's job, and repeating it
/// per row would only add a lookup. <see cref="PpRanking"/> also uses <see cref="PlayQualifies"/>,
/// because it already joins <c>users</c> for the global rankings' own, wider, delisting rule
/// (restricted AND deleted).
/// </para>
///
/// <para>
/// The fragments take the table alias to qualify, because their call sites already use different
/// ones (<c>s</c>, <c>sc</c>, <c>best</c>). They interpolate only C# literals supplied by this
/// codebase, never request data.
/// </para>
/// </summary>
public static class BeatmapLeaderboard
{
    /// <summary>
    /// A play is on a board: it qualifies (<see cref="PlayQualifies"/>) and its player is listed
    /// (<see cref="PlayerListed"/>). The fragment for every query that reads other players' rows.
    /// <paramref name="board"/> defaults to the <c>@wantRanked</c> parameter the two per-map board
    /// queries bind; pass <c>"true"</c> for "the ranked board" outright.
    /// </summary>
    public static string OnBoard(string score, string board = "@wantRanked")
        => $"{PlayQualifies(score, board)} AND {PlayerListed(score)}";

    /// <summary>
    /// The PLAY half of <see cref="OnBoard"/>: it passed, and its ranked flag matches the board
    /// being read. Says nothing about the account; use it alone only where the account is already
    /// settled (see the class summary).
    /// </summary>
    public static string PlayQualifies(string score, string board = "@wantRanked")
        => $"{score}.passed AND {score}.ranked = {board}";

    /// <summary>
    /// The PLAYER half of <see cref="OnBoard"/>: the row's account is not restricted. A
    /// self-contained anti-join on <c>users</c>' primary key rather than a join the caller has to
    /// add, so it drops into any query (several board queries already join <c>users u</c> for
    /// display, and others join nothing) without a second alias to keep apart. Read every time,
    /// never stored, so unrestricting an account restores its rows with no data change.
    /// </summary>
    public static string PlayerListed(string score)
        => $"NOT EXISTS (SELECT 1 FROM users board_delisted WHERE board_delisted.id = {score}.user_id AND board_delisted.restricted)";

    /// <summary>
    /// Which board a map serves, by its set's CURRENT status: true for the ranked board ('ranked',
    /// 'loved'), false for the unranked one ('pending', 'unranked'), null for none (hidden, wip,
    /// removed, or no such beatmap). The game client makes the same decision from the wire status in
    /// <c>GlobalLeaderboardAvailability.Resolve</c>; WireCompat's LeaderboardAvailabilityParityTest
    /// pins the two together.
    ///
    /// <para>'wip' (backlog 476) has none on purpose: osu! gives a WIP map no leaderboard, every
    /// shipped client already resolves BeatmapOnlineStatus.WIP to no board, and 'hidden' goes out
    /// as the same "wip" wire string, so the client could not tell a WIP board from a hidden set's
    /// empty one anyway. Plays on a WIP map are still stored (unranked, as on any non-ranked set)
    /// and appear on its unranked board once the mapper submits it as Pending.</para>
    /// </summary>
    public static bool? BoardFor(string? setStatus) => setStatus switch
    {
        "ranked" or "loved" => true,
        "pending" or "unranked" => false,
        // 'wip', 'hidden', 'removed' and anything unknown: no board.
        _ => null,
    };

    /// <summary>
    /// The difficulty is in its set now. One the mapper has taken out keeps its row and its plays but loses
    /// its filename (<c>PackageIngest</c>), and gets it back if a later upload brings it back.
    /// </summary>
    public static string Live(string beatmap) => $"{beatmap}.filename IS NOT NULL";

    /// <summary>
    /// The status that decides a map's board (<see cref="BoardFor"/>) and whether its plays rank and earn pp:
    /// its set's current one, or NULL for a difficulty that is not in the set now.
    /// </summary>
    public static string BoardStatus(string beatmap, string set) => $"CASE WHEN {Live(beatmap)} THEN {set}.status END";

    /// <summary>
    /// The board's ordering: highest total score first, the EARLIER submission (lower id) winning a
    /// tie. Used both to fold a player's plays down to their best (as the tail of a
    /// <c>DISTINCT ON (user_id)</c> ordering) and to sort the folded rows into the board.
    /// </summary>
    public static string Order(string score)
        => $"{score}.total_score DESC, {score}.id ASC";

    /// <summary>
    /// The comparison form of <see cref="Order"/>: true when the row aliased
    /// <paramref name="score"/> sits ABOVE the score bound to the <c>@totalScore</c> /
    /// <c>@scoreId</c> parameters. Counting the rows that satisfy it is what makes a 1-based board
    /// position.
    /// </summary>
    public static string Outranks(string score)
        => $"({score}.total_score > @totalScore OR ({score}.total_score = @totalScore AND {score}.id < @scoreId))";

    /// <summary><see cref="Outranks"/> against another row of the same query instead of the bound parameters.</summary>
    public static string OutranksRow(string score, string other)
        => $"({score}.total_score > {other}.total_score OR ({score}.total_score = {other}.total_score AND {score}.id < {other}.id))";

    /// <summary>
    /// FIRST PLACES: every ranked map whose leaderboard's rank-1 row belongs to <c>@id</c>, as that
    /// row. Embed as a subquery (aliased <c>best</c> for the profile's score-row SELECT), and join
    /// <c>beatmaps</c> / <c>beatmapsets</c> on <c>beatmap_id</c> for the display columns.
    ///
    /// <para>
    /// Columns: <c>id</c>, <c>beatmap_id</c>, <c>user_id</c>, <c>rank</c>, <c>completion</c>,
    /// <c>accuracy</c>, <c>total_score</c>, <c>max_combo</c>, <c>passed</c>, <c>ranked</c>,
    /// <c>pp</c>, <c>ended_at</c>, <c>mods</c> (text), <c>statistics</c> (text),
    /// <c>maximum_statistics</c> (text), <c>has_replay</c>. Callers project the subset they render;
    /// the list is wide enough to serve the game client's score rows as well as the website's,
    /// which is the point of there being one definition rather than two.
    /// </para>
    ///
    /// <para>
    /// It reads straight for the board's TOP row per map rather than folding per user first: the
    /// board's rank-1 row is the maximum of <see cref="Order"/> over the per-user bests, and a
    /// player's best is itself the maximum of that same ordering over their own plays, so the
    /// two-step fold and this one-step <c>LIMIT 1</c> select the same row. Taking the shortcut keeps
    /// the tie-break identical by construction (it is literally <see cref="Order"/>) instead of by
    /// inspection.
    /// </para>
    ///
    /// <para>
    /// The top row is read from <see cref="OnBoard"/>, listing rule included, so a restricted player's row is
    /// never a map's top row and the best LISTED player there holds the #1 instead, exactly as the
    /// board shows it. The candidate-map pruning only needs the play half
    /// (<see cref="PlayQualifies"/>): it is about <c>@id</c>'s own plays, and a restricted
    /// <c>@id</c> holds nothing anyway because their rows are on no board.
    /// </para>
    ///
    /// <para>
    /// COMPUTED ON READ, no table and no migration: the candidate maps are pruned to the ones the
    /// user has a board-eligible play on (they cannot hold #1 anywhere else), and each map's top row
    /// is an index-order read of <c>ix_scores_leaderboard (beatmap_id, ranked, total_score DESC)</c>,
    /// which 001_init.sql already created for the boards themselves. The LATERAL is what gets that
    /// read: a <c>DISTINCT ON (beatmap_id)</c> over the same maps sorts every play on them.
    /// </para>
    /// </summary>
    public static readonly string FirstPlacesOfUserSql =
        $"""
         SELECT board.id, board.beatmap_id, board.user_id, board.rank, board.completion, board.accuracy,
                board.total_score, board.max_combo, board.passed, board.ranked, board.pp,
                board.ended_at, board.mods, board.statistics, board.maximum_statistics, board.has_replay
         FROM (
             SELECT DISTINCT mine.beatmap_id
             FROM scores mine
             JOIN beatmaps bm ON bm.id = mine.beatmap_id
             JOIN beatmapsets bset ON bset.id = bm.set_id
             WHERE mine.user_id = @id AND {PlayQualifies("mine", "true")}
               AND bset.scoring_status = 'ranked' AND {Live("bm")}
         ) candidate
         CROSS JOIN LATERAL (
             SELECT sc.id, sc.beatmap_id, sc.user_id, sc.rank, sc.completion, sc.accuracy,
                    sc.total_score, sc.max_combo, sc.passed, sc.ranked, sc.pp,
                    sc.ended_at, sc.mods::text AS mods,
                    sc.statistics::text AS statistics, sc.maximum_statistics::text AS maximum_statistics,
                    sc.replay_key IS NOT NULL AS has_replay
             FROM scores sc
             WHERE sc.beatmap_id = candidate.beatmap_id AND {OnBoard("sc", "true")}
             ORDER BY {Order("sc")}
             LIMIT 1
         ) board
         WHERE board.user_id = @id
         """;
}
