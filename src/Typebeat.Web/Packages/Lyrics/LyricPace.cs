namespace Typebeat.Web.Packages.Lyrics;

/// <summary>
/// Typing-pace statistics + star rating for a lyric map, the numbers the client's song select
/// shows and the exact difficulty formula it stores. Ports, from typebeat-osu:
///
///  - pace: LyricPaceStatistics.Compute
///    (typebeat.Game.Rulesets.TypeBeat/Beatmaps/LyricPaceStatistics.cs), in three deliberate
///    shapes. <see cref="PaceStatistics.AverageWpm"/> is the WHOLE-MAP rate: every counted line's
///    typeable cells over its sung word spans plus every pause (inside a line, inside a word, or
///    between lines) charged up to <see cref="max_pause_ms"/> of playback time, so a line is
///    weighted by how long it is sung rather than getting one vote.
///    <see cref="PaceStatistics.LineAverageWpm"/> is the figure that averaged before it, the
///    unweighted mean of the per-line (cells / boundary window) rates, kept as the companion the
///    whole-map rate is read against. <see cref="PaceStatistics.TargetWpm"/> is neither: it is the
///    map's hardest window BY RAW SPEED, read off the difficulty model's chunked axis
///    (<see cref="LyricDifficulty.TargetWpm"/>) and re-expressed at
///    <c>LyricDifficulty.TargetWindowSeconds</c>, floored at the whole-map rate.
///    The word convention is the TYPING-TEST one, so WPM here means what it means on MonkeyType,
///    on the in-game HUD and on the results screen; the map's true word length is published
///    separately as <see cref="PaceStatistics.AverageCharsPerWord"/> rather than left implicit in
///    a CPM:WPM ratio nobody could read off the page.
///  - stars: <see cref="LyricDifficulty"/>, mirroring the game's
///    typebeat.Game.Rulesets.TypeBeat.Beatmaps.LyricDifficulty. That file's own summary is the
///    model description; since the difficulty rework the SHIPPED reading is its CHUNKED ENDURANCE
///    axis (<c>LyricDifficulty.Live</c>), and since v27 the only one (the envelope model the target
///    figure above used to read is deleted). Unlike the pace,
///    the rating DOES use unit target times (a word occupies the timeline from its onset to the
///    end of its sung span) and, since the rework, the words' authored syllable boundaries too.
/// </summary>
public static class LyricPace
{
    /// <summary>
    /// Bumped whenever the pace/star arithmetic changes shape. Stamped on beatmap rows at
    /// ingest (<c>beatmaps.pace_version</c>); rows below it are recomputed from their stored
    /// .osu blob at startup (<see cref="PaceBackfill"/>). v1 = perfect-play cells/5 pace,
    /// v2 = boundary-window real-count pace, v3 = strain-based star rating (LyricDifficulty;
    /// pace WPM/CPM unchanged), v4 = per-word strain sum (sustained difficulty counts),
    /// v5 = per-character window floor (fast multi-char words no longer over-capped),
    /// v6 = freestyle cells counted (a line flagged <c>"freestyle": true</c> keeps its '&amp;'
    /// markers, and each is a real cell). v6 is a no-op for every map without a flagged line,
    /// so the backfill rewrites existing rows with byte-identical values.
    /// v7 = <c>beatmaps.skippable_s</c> is written alongside the pace numbers
    /// (<see cref="InstrumentalGaps.SkippableSeconds"/>, the play-time gate's skip allowance;
    /// 016_refund_skip_gate.sql). The pace/star arithmetic itself is unchanged at v7, so the
    /// backfill rewrites every other column with byte-identical values; the bump exists purely to
    /// make it revisit every row and fill the new column from the stored blob.
    /// v8 = <c>beatmaps.lyrics</c> is written alongside (ParsedDifficulty.LyricsText, the
    /// lyrics: search operator's haystack and the set page's lyrics display text;
    /// 018_lyrics_search.sql). As at v7 the arithmetic is unchanged; the bump revisits every
    /// row to fill the new column.
    /// v9 = the star arithmetic really changes (backlog 115/119): per-word strain splits into a
    /// fast decaying DENSITY plus a slow ENDURANCE moving average, and <c>star_scale</c> is
    /// re-anchored on the live ranked catalogue. Every rating moves, so this bump exists to make
    /// the backfill re-rate the whole catalogue and hand every score on it to
    /// <see cref="PpBackfill"/>. IT ALSO SPENDS THE DEFERRAL BELOW: re-parsing the stored blob is
    /// how the re-rate happens, so `.osz`-conversion maps are now re-derived against the
    /// punctuated text and their word and cell counts move with it. That was always what a bump
    /// to 9 would mean; taking the star change forced the decision, and it has been taken
    /// deliberately rather than absorbed by accident.
    /// v10 = the star arithmetic changes again (backlog 127): `per_char_floor_ms` 25 to 50 and
    /// `star_scale` 0.1675 to 0.23. The floor is the one that matters, because unlike a rescale it
    /// changes SHAPE and therefore ORDER: it raises the minimum window a word can be judged over,
    /// which lowers the load of the fastest words most, so short dense difficulties fall relative
    /// to sustained ones. Measured over the live ranked catalogue every rating rises (mean 1.27x,
    /// range 2.72 to 7.81), no base rating clamps, and the pool reorders by up to 7 places. As at
    /// v9 the bump exists to make the sweep re-rate every stored row and hand its scores to
    /// PpBackfill.
    /// v11 = <c>beatmaps.peak_wpm</c>, <c>peak_cpm</c> and <c>wpm_curve</c> are written alongside
    /// (<see cref="LyricWpmCurve"/>, the rolling-window pace the set page's WPM tab graphs;
    /// 028_wpm_curve.sql). As at v7 and v8 the pace and star ARITHMETIC IS UNCHANGED, so every
    /// column that already existed rewrites byte-identically and no rating and no pp value moves;
    /// the bump exists purely to make the sweep revisit every row and fill the new columns from the
    /// stored blob.
    ///
    /// v12 = the star rating loses its CEILING (backlog 118). <see cref="LyricDifficulty"/> used to
    /// end in a flat clamp to 10, which was chosen to keep a star badge sane but also truncated the
    /// two ratings that exist only to price rate mods. So <c>difficulty_rating</c> is expected to
    /// rewrite byte-identically for the whole live catalogue (its hardest difficulty reads 7.81 and
    /// nothing has ever reached the ceiling at rate 1.0), while <c>sr_dt</c> moves on every map that
    /// was sitting at exactly 10, which was 3 of the 5 real reference maps. That reprices every
    /// stored Double Time score on those maps, upward and substantially (pp goes as SR^2.00, so a
    /// rating of 16.33 rather than 10.00 is 2.67x), and every stored Half Time score on them too,
    /// in both directions, because the mirror in <c>PerformancePoints.HalfTimeMultiplier</c> is a
    /// function of <c>sr_dt</c> and several maps were only taking its flat fallback because
    /// <c>sr_dt</c> had been truncated. As at v9 and v10 the bump exists to make the sweep re-rate
    /// every stored row and hand its scores to <see cref="PpBackfill"/>; the pp FORMULA does not
    /// move, so <c>PerformancePoints.VERSION</c> deliberately stays where it is.
    ///
    /// v13 = <c>beatmaps.sr_literate</c>, <c>sr_literate_dt</c> and <c>sr_literate_ht</c> are
    /// written alongside (029_literate_stars.sql): the same three star ratings for the map the
    /// client's LITERATE mod converts this one into, which since backlog 144 is what prices a
    /// Literate play, in place of the flat 1.06 pp multiplier that has been removed. As at v7, v8
    /// and v11 the pace and star ARITHMETIC IS UNCHANGED (<see cref="LyricDifficulty.Compute"/>
    /// defaults to the plain stream, so every existing column rewrites byte-identically and no
    /// existing rating moves); the bump exists purely to make the sweep revisit every row and fill
    /// the three new columns from the stored blob. It is NOT free for scores, unlike v7/v8/v11: the
    /// sweep stamps <c>pp_version = 0</c> on every score of every row it rewrites, so the whole
    /// score table reprices at the next boot. That is wanted here anyway, because
    /// <c>PerformancePoints.VERSION</c> bumps in the same change and every stored Literate play has
    /// to lose its 1.06 and gain its honest rating.
    ///
    /// v14 = the star rating gains a LENGTH term (backlog 152).
    /// <see cref="LyricDifficulty.Compute"/> now adds <c>0.12 * max(0, log10(cells/100))</c> to the
    /// strain curve, so every rating of every map over 100 typeable cells rises, by up to +0.17 on
    /// the live catalogue and monotonically in the cell count. All six stored star columns move
    /// together (the bonus depends on the CELL COUNT, so it is the same on every rate and larger on
    /// the Literate ones), which also finally reprices the <c>sr_dt</c> rows still carrying the old
    /// flat ceiling of 10. The pace columns themselves are untouched: no word or cell count and no
    /// WPM figure changes, only the ratings. This one is NOT free for scores and is not meant to
    /// be: <c>PerformancePoints.VERSION</c> bumps to 16 in the same change, having DELETED its own
    /// length factor, so every stored row reprices against both halves of the migration at once.
    ///
    /// v15 = WPM IS REDEFINED as CPM / <see cref="CHARS_PER_WORD"/> (backlog 169/170), mirroring the
    /// game. A word is now five typeable cells, the typing-test convention, instead of a real
    /// whitespace-delimited word, so <c>beatmaps.wpm</c> and <c>peak_wpm</c> and every point of
    /// <c>wpm_curve</c> move on every map whose average word is not exactly 5 cells long, which is
    /// every map: the five shipped ones measure 4.11 to 4.57 cells per word, so their advertised
    /// WPM falls by the same proportion (charsPerWord / 5, i.e. to between 0.82x and 0.91x). The
    /// word length the old CPM:WPM ratio encoded implicitly is now published outright as
    /// <see cref="PaceStatistics.AverageCharsPerWord"/>, which the set page prints under Average
    /// WPM; it needs no column, being <c>char_count / word_count</c> off two columns that already
    /// exist and do not move. NOTHING ELSE MOVES, and that is checked rather than assumed:
    /// <c>difficulty_rating</c> and the five rate/Literate ratings, <c>word_count</c>,
    /// <c>char_count</c>, <c>peak_cpm</c>, <c>skippable_s</c> and <c>lyrics</c> all rewrite
    /// byte-identically, because only the FORMULA CONSUMING the counts changed and no count did.
    /// <c>PerformancePoints.VERSION</c> deliberately stays where it is: pp reads star ratings, never
    /// a WPM or a CPM. The sweep is still not free for scores, for the mechanical reason v13 was
    /// not: it stamps <c>pp_version = 0</c> on every score of every row it rewrites, so the whole
    /// score table reprices at the next boot, to identical values. That has been accepted rather
    /// than gated. The <c>wpm:</c> search filter is deliberately NOT rescaled either: a saved search
    /// or a shared URL carrying a wpm range keeps working and simply means the new figure. The
    /// <c>cpm:</c> filter is a different matter and WAS a bug, fixed in the same change:
    /// <see cref="Search.BeatmapSearchSql"/> derived it as <c>wpm * char_count / word_count</c>,
    /// which was the old identity exactly, and would now read <c>cpm * charsPerWord / 5</c>. It is
    /// <c>wpm * 5</c> from here on.
    ///
    /// <para>BACKLOG 202 WIDENED <see cref="Typeability.PUNCTUATION"/> by seven marks (dollar sign,
    /// percent sign, caret, asterisk, the two angle brackets and the forward slash) and DELIBERATELY
    /// DID NOT BUMP THIS. Every mark but the hyphen is still deleted from the DEFAULT stream that
    /// every stat here is measured on, so a newly supported mark WEDGED INSIDE a word ("up/down",
    /// "100% off") derives exactly what it derived while it was being stripped outright. A mark
    /// standing as its OWN token does not: "ride / or" used to normalize to "ride or" and now
    /// normalizes to "ride / or", whose default stream keeps both authored spaces instead of one,
    /// i.e. one extra cell. That is the behaviour the original thirteen have always had ("a , b" has
    /// always been "a  b"), and it can only reach a stored row through this sweep, so leaving VERSION
    /// alone is exactly what keeps every existing beatmap row (word count, cell count, pace, the six
    /// ratings and therefore pp) byte-identical. The next bump, whenever one comes for its own
    /// reasons, will drag that re-derive along just as v9 dragged task 59's.</para>
    ///
    /// <para>v16 = A FREESTYLE SLOT IS PRICED AT A QUARTER OF A CELL by the star rating (backlog
    /// 211). <see cref="LyricDifficulty"/> used to drop freestyle markers from its cell stream
    /// outright, so a freestyle section was worth exactly nothing to the rating while paying full
    /// price in scoring; a slot is now worth 0.25 of an ordinary cell in the per-word cost, in the
    /// per-character window floor and in the length bonus' cell accumulator, and a token of nothing
    /// but markers is a word rather than being dropped from the map. This is v6's other half: v6
    /// made those markers count towards the PACE, and the rating has caught up. All six star
    /// columns rise on a map with any flagged freestyle line, and NOTHING moves on a map without
    /// one, which is not a tolerance claim: the weight is a cell COUNT, that count is zero there,
    /// so every such row rewrites bit-identically. The pace columns are untouched either way, no
    /// word or cell count and no WPM figure changes. It is NOT free for scores and is not meant to
    /// be: the sweep stamps <c>pp_version = 0</c> on every score of every row it rewrites, so a
    /// play on a freestyle map reprices against its honest rating.
    /// <c>PerformancePoints.VERSION</c> deliberately stays where it is, exactly as at v12: the
    /// quarter reaches pp through the star ratings and the pp FORMULA does not move. It also fills
    /// a new column, as v7, v8, v11 and v13 did for theirs: <c>beatmaps.freestyle_cell_count</c>
    /// (031_freestyle_cell_count.sql), the map's freestyle slot count as parsed. AND IT IS THE
    /// BUMP THE PARAGRAPH ABOVE NAMES: backlog 202's widened punctuation reaches stored rows only
    /// through a sweep, so an .osz-conversion map whose lyrics carry a mark STANDING AS ITS OWN
    /// TOKEN re-derives one cell longer here. That was deferred to whatever bump came next for its
    /// own reasons, and this is that bump.</para>
    ///
    /// <para>BACKLOG 255 MADE BRACKETS LITERAL AND ADDED TWO MORE MARKS (underscore and tilde),
    /// AND DELIBERATELY DID NOT BUMP THIS EITHER. Two changes, and neither can move a stored row.
    /// The brackets are gated on the file's FORMAT VERSION
    /// (<c>BeatmapPackageParser.LiteralBracketsFromVersion</c>): every map stored before that
    /// change carries a v1 magic line, so it re-parses with the backing-vocal strip exactly as it
    /// always did, and only a v2 file (which nothing has uploaded yet) keeps a literal bracket. The
    /// two new marks are the backlog 202 case again, verbatim: both are deleted from the DEFAULT
    /// stream by <see cref="Typeability.DefaultChar"/> like every non-hyphen mark, so one wedged
    /// inside a word ("well_known") derives exactly what it derived while it was stripped outright,
    /// and only one STANDING AS ITS OWN TOKEN ("ride _ or") would re-derive one cell longer. As at
    /// 202, that can reach a stored row only through this sweep, so leaving VERSION alone is what
    /// keeps every existing beatmap row byte-identical, and the next bump taken for its own reasons
    /// will drag the re-derive along just as v16 dragged 202's.</para>
    ///
    /// <para>v17 = THE STAR RATING IS A DIFFERENT MODEL (backlog 269). The strain curve is gone:
    /// per-word density and endurance, line pressure, the rhythm cv multiplier, the run and
    /// word-repetition factors, the duration-weighted soft maximum and <c>star_scale</c> with its
    /// power all went with it. <see cref="LyricDifficulty"/> now lays the map out as a timeline of
    /// 50 ms bins, measures the pace of sliding windows from 1.36 seconds up to the map's own length
    /// against S(t), the WPM the fastest humans sustain for t seconds, and sums the map's FEATS:
    /// the highest-ratio window at any duration, then the highest of what is left over after its
    /// bins are consumed, and so on, weighted 0.25^k and normalised so that record pace throughout
    /// rates 10.6. Two consequences beyond the numbers. First, INTER-WORD SPACES ARE CELLS here now,
    /// as they have always been for the pace, which also widens the length bonus' own accumulator
    /// (its clamp still gives a sub-100-cell map nothing). Second, every feat is scored against
    /// HUMAN ABILITY rather than against the map's own peak, so a cut version can no longer outrate
    /// the full version it was cut from. Measured over the 94 ranked difficulties with a per-word
    /// extract, the mean shift is +0.10 stars at a Spearman of 0.935, the Double Time premium falls
    /// from x1.55 to x1.34 and Half Time reads x0.82; a map whose whole sung timeline is under
    /// about a second and a half now rates its length term alone, since no window fits on it. All
    /// six star columns move, so the sweep re-rates the whole catalogue and stamps
    /// <c>pp_version = 0</c> on every score it touches, exactly as at v9, v10, v12 and v14. The
    /// pace columns are untouched: no word or cell count that this file publishes and no WPM figure
    /// changes, only the ratings. <c>PerformancePoints.VERSION</c> deliberately stays where it is,
    /// as at v12 and v16: the new ratings reach pp through the star columns and the pp FORMULA does
    /// not move. This backfill has to COMPLETE before any pp version bump lands, or PpBackfill
    /// prices the catalogue against ratings this sweep is still rewriting.</para>
    ///
    /// <para>v18 = <c>beatmaps.target_wpm</c> IS WRITTEN ALONGSIDE (backlog 272,
    /// 033_target_wpm.sql): <see cref="PaceStatistics.TargetWpm"/>, the average WPM across the
    /// FASTEST FIFTH of the map's lyric lines, which is the pace its demanding stretches ask for.
    /// It is the same per-line estimator <c>wpm</c> itself is (a line's typeable cells over its
    /// boundary window, unweighted across lines), taken over the top
    /// <c>target_line_fraction</c> of the lines instead of all of them, so it can never read below
    /// the stored average. As at v7, v8, v11 and v13 THE ARITHMETIC OF EVERY EXISTING COLUMN IS
    /// UNCHANGED: the new figure is a second selection over the same per-line rates the average is
    /// already taken over, nothing that feeds a count, a pace or a rating moves, and every column
    /// that already existed rewrites BYTE-IDENTICALLY. The bump exists purely to make the sweep
    /// revisit every row and fill the new one from the stored blob. The pages this feeds drop the
    /// CPM readouts in the same change (a CPM has been its WPM times five exactly since v15, so
    /// <c>peak_cpm</c> told a reader nothing <c>peak_wpm</c> did not); the COLUMN stays and stays
    /// written, since the <c>cpm:</c> search filter derives from <c>wpm</c> anyway and dropping a
    /// stored column would buy nothing.
    /// It is still not free for scores, for the mechanical reason v13 and v15 were not:
    /// <see cref="PaceBackfill"/> stamps <c>pp_version = 0</c> on every score of every row it
    /// rewrites, so the whole score table reprices at the next boot, TO IDENTICAL VALUES (pp reads
    /// star ratings, never a WPM figure, and no rating moves here).
    /// <c>PerformancePoints.VERSION</c> deliberately stays where it is. Note the ordering against
    /// v17: that sweep re-rated the whole catalogue and has already COMPLETED on production
    /// (shipped 2026-09-09), so this bump follows it cleanly rather than racing it.</para>
    ///
    /// <para>v19 = THE STAR RATING IS A DIFFERENT MODEL AGAIN (backlog 273, the ENVELOPE model; the
    /// item's own text calls it "SR v18" because it was written before backlog 272 took v18 for
    /// <c>target_wpm</c>, so the model may still be called that in prose but the constant is 19).
    /// The v17 FEATS TAIL is gone (the greedy non-overlapping extraction, <c>feat_decay</c>,
    /// <c>feat_max</c>, <c>feat_floor</c>, <c>feat_min_seconds</c> and the weight epsilon) and SO IS
    /// THE LENGTH TERM (backlog 152's additive <c>0.12 * max(0, log10(cells/100))</c>). The timeline,
    /// the cells, the 50 ms bins, the capability curve and the window schedule are all unchanged.
    /// What replaces the tail: the hardest window at any scheduled duration sets the RANGE
    /// (<c>10.6 / (1 + 1/3) * ratio_0</c> is its floor), and where the map lands inside that range is
    /// decided by how many of its CHARACTERS sit near that peak difficulty, each weighted
    /// <c>(env/ratio_0)^8</c> with no cutoff and summed to N, the range filling as
    /// <c>1 - exp(-N/500)</c>. The reason is that the feats tail credited a map for how many windows
    /// its difficulty happened to SPLIT INTO: eight two-second bursts filled eight slots while two
    /// sixty-second sections filled two, so burst-built maps read about 7% too high, a map that was
    /// one long feat had nothing to add, and a cut sharing its full version's hardest part could tie
    /// it. Counting characters instead of windows cannot be gamed by chopping. Length now counts
    /// ONLY through the characters it adds, which is a much softer signal than the old term: padding
    /// a 123 s sustain with 60 s of 60 WPM singing is worth about +0.09%.
    /// Measured over the 94 ranked difficulties with a per-word extract, the mean shift is -0.69
    /// stars against v17 at a Spearman of 0.985 and -0.59 against the pre-269 strain rating at 0.948;
    /// the median map fills 48% of its range (p10 15%, p90 78%), no cut outrates its full version in
    /// any of the 7 pairs, and the Double Time premium reads x1.386 against Half Time's x0.800. The
    /// biggest falls are the burst-built maps and the biggest rises the sustained ones. A map whose
    /// whole sung timeline is under the smallest scheduled window now rates EXACTLY zero rather than
    /// its length term (there is no length term to rate).
    /// All six star columns move, so the sweep re-rates the whole catalogue and stamps
    /// <c>pp_version = 0</c> on every score it touches, exactly as at v9, v10, v12, v14 and v17. The
    /// pace columns are untouched: no word or cell count and no WPM figure changes, only the ratings.
    /// <c>PerformancePoints.VERSION</c> deliberately stays at 21, as at v12, v16 and v17: the new
    /// ratings reach pp through the star columns and the pp FORMULA does not move. As at v17, this
    /// backfill has to COMPLETE before any pp version bump lands, or PpBackfill prices the catalogue
    /// against ratings this sweep is still rewriting.</para>
    ///
    /// <para>v20 = THE STAR ANCHOR MOVES FROM 10.6 TO 12.0 (backlog 273's recorded alternative, now
    /// taken). This is a ONE CONSTANT change: <c>LyricDifficulty.stars_at_human_peak</c>, what a map
    /// typing at the record pace throughout with its range filled is worth. Nothing else about the
    /// envelope model moves, and the model is LINEAR in that constant, so every stored rating simply
    /// multiplies by <c>12 / 10.6</c> (about x1.132) and NOTHING can reorder: the six star columns
    /// keep their ordering exactly, cuts still sit under their full versions, and the rate premiums
    /// (Double Time x1.386, Half Time x0.800) are ratios and do not move at all. The reason is the
    /// one v19 measured and left on the table: the envelope at 10.6 read a mean 0.59 star BELOW the
    /// pre-269 strain ratings the pool had been shown, because the median map fills only 48% of its
    /// range and therefore lands near the floor rather than near the anchor. 12.0 restores that mean
    /// without touching a single shape in the model. Record pace with the range filled now rates
    /// 12.0 and the hardest window alone rates 12.0 / 1.3333 (about 9.0).
    /// All six star columns move, so <see cref="PaceBackfill"/> re-rates the whole catalogue at boot
    /// and stamps <c>pp_version = 0</c> on every score of every row it rewrites, exactly as at v9,
    /// v10, v12, v14, v17 and v19, so <see cref="PpBackfill"/> reprices the score table in the same
    /// startup. The pace columns are untouched: no word or cell count and no WPM figure changes,
    /// only the ratings. <c>PerformancePoints.VERSION</c> deliberately stays at 21, as at v12, v16,
    /// v17 and v19: pp reads the ratings as INPUTS, so every pp value here moves through
    /// <c>SR_eff</c> alone and the pp FORMULA does not move, which is exactly the intended
    /// repricing. Note the ordering against v19: that sweep has already COMPLETED on production
    /// (shipped 2026-09-09, the catalogue re-rated at 10.6), so this bump follows it cleanly rather
    /// than racing it, and it is the bump that INVALIDATES those 10.6-scale rows.
    ///
    /// <para>v20 ALSO CARRIES THE TARGET'S ELIGIBILITY FLOOR (backlog 274), which is a pace change
    /// and not a star one, folded in here because v20 is unshipped and its sweep rewrites
    /// <c>target_wpm</c> anyway. Only a line of at least <see cref="target_line_min_words"/> words
    /// can enter the fastest fifth <see cref="PaceStatistics.TargetWpm"/> averages: a two-word
    /// interjection is over almost as soon as it begins, so its boundary window reads as an enormous
    /// rate, and one such line was able to define a whole map's target. A map on which no line
    /// clears the floor falls back to the pre-274 pool of every counted line, so no map loses its
    /// target and the column's NULL rule is untouched. <c>target_wpm</c> therefore moves, downward
    /// or not at all, on any map with a fast short line, and NOTHING ELSE in this file moves:
    /// <c>wpm</c>, the counts, the curve columns and all six ratings rewrite byte-identically,
    /// because the floor only ever picks which per-line rates the second selection reads. THE 272
    /// INVARIANT DIES WITH IT: <c>target_wpm &gt;= wpm</c> was guaranteed while the pool was every
    /// counted line and is now merely usual, since an ineligible fast line raises the average and
    /// not the target.</para>
    ///
    /// <para>v21 = THE STAR RATING IS A DIFFERENT MODEL AGAIN, AND THE PACE FIGURES CHANGE SHAPE
    /// WITH IT (the difficulty rework). Three separate things move, and every one of them rewrites
    /// stored columns.</para>
    ///
    /// <para>FIRST, THE RATING. <see cref="LyricDifficulty"/>'s shipped reading is no longer the
    /// envelope model but its CHUNKED ENDURANCE axis (<c>LyricDifficulty.Live</c>), which cuts the
    /// map into chunks and scores each as a window of its own, and the rating now carries two
    /// adjustments the envelope never had: TYPABILITY (<see cref="TypabilityIndex"/>, how hard the
    /// line's own text is to type, measured against the 136M Keystrokes study and gated on a map
    /// carrying scores for half its weighted cells) and RHYTHMIC COMPLEXITY
    /// (<see cref="RhythmicComplexity"/>, how much keeping perfect timing forces a change of pace).
    /// The rating also takes a JUDGEMENT ARM now, because the two mods that move the engine's own
    /// windows (Easy and Hard Rock) change which intervals a press may land in and therefore what
    /// the rhythm arm reads. All six stored star columns move, and so does every entry of the new
    /// <c>beatmaps.ratings</c> matrix, so the sweep re-rates the whole catalogue and stamps
    /// <c>pp_version = 0</c> on every score of every row it rewrites, exactly as at v9, v10, v12,
    /// v14, v17, v19 and v20.</para>
    ///
    /// <para>SECOND, THE PACE. <see cref="PaceStatistics.AverageWpm"/> is now the WHOLE-MAP rate
    /// over the time the map is actually sung (<c>SungWindow</c>, pauses counted up to
    /// <c>break_min_ms</c> and real breaks dropped whole; both replaced at v23), where it used to be the unweighted
    /// mean of the per-line rates; that old figure survives as
    /// <see cref="PaceStatistics.LineAverageWpm"/>, which is NOT stored in a column of its own. A
    /// CELL also narrows: <see cref="Typeability.IsTypeable"/> rather than
    /// <see cref="Typeability.IsCell"/>, so FREESTYLE SLOTS no longer count towards the pace, on the
    /// argument that no map can ask for a particular speed in a slot that takes any key. So
    /// <c>beatmaps.wpm</c> moves on EVERY map (the denominator changed), and <c>char_count</c> moves
    /// on any map carrying a freestyle line, which reverses v6's half of that decision while leaving
    /// <c>freestyle_cell_count</c> itself exactly where it was: it is now an ADDITION to the cell
    /// count rather than a subset of it.</para>
    ///
    /// <para>THIRD, THE TARGET. <c>beatmaps.target_wpm</c> is no longer a per-line selection at all
    /// (v18's fastest fifth and v20's three-word eligibility floor are both gone, along with
    /// <c>target_line_fraction</c> and <c>target_line_min_words</c>). It is now the map's hardest
    /// window BY RAW SPEED, read from the difficulty model's ENVELOPE arm and re-expressed at
    /// <c>LyricDifficulty.TargetWindowSeconds</c>, and it is FLOORED at the whole-map average so a
    /// map whose hardest stretch is slower than its own relentless pace reports the average rather
    /// than a target below it. The column's NULL rule is untouched (033_target_wpm.sql): the only
    /// row null for arithmetic reasons is still a map with no counted line.</para>
    ///
    /// <para>UNLIKE v12, v16, v17, v19 and v20, THIS ONE DOES MOVE THE PP FORMULA:
    /// <c>PerformancePoints.VERSION</c> bumps to 24 in the same change, and pp now needs a
    /// DIFFICULT-CHARACTER count per map as well as a rating, which is what the new
    /// <c>beatmaps.ratings</c> matrix (034_ratings_matrix.sql) carries. As at v17 and v19 this
    /// backfill has to COMPLETE before the repricing means anything, and it does: a row whose
    /// matrix entry is still missing leaves its plays PENDING, exactly as an unfilled
    /// <c>sr_dt</c> does, rather than pricing them against a rating that is not theirs.</para>
    ///
    /// <para>v22 = THE CHUNKED AXIS MOVES AGAIN, AND AUTHORED PAUSES REACH THE RATING (PR 2, the
    /// game's difficulty calculator Version 4). Four things move, and all but the last are mirrored
    /// from the game rather than decided here.</para>
    ///
    /// <para>FIRST, THE LAYOUT AND THE DIALS. <see cref="ChunkedEndurance"/> reads the map through
    /// the OVERLAPPING window profile with the Star Rating Sandbox's active dials instead of the
    /// anchored chunk grid; a play shaped by Literate or a judgement mod has its runs decided on the
    /// base material (<c>LyricDifficulty.RateChunked</c>'s base pass) so a mod cannot dissolve one;
    /// and under Literate a run of capitals or shifted marks carries a Shift surcharge in the chunk
    /// strain's demand.</para>
    ///
    /// <para>SECOND, THE CHARACTER FLOOR. <c>LyricDifficulty.MinimumWindowChars</c> goes from 0 to
    /// 16, so the envelope arm's hardest window must carry at least sixteen weighted characters.
    /// That arm feeds no rating, only <c>beatmaps.target_wpm</c>, which therefore moves on any map
    /// whose fastest burst was shorter than that.</para>
    ///
    /// <para>THIRD, THE PAUSES. A word's authored rests (<see cref="WordPause"/>, the editor's
    /// Insert Pause, stored per word as a <c>pauses</c> array, or the older single <c>pause</c>
    /// object) are now parsed, validated through <see cref="PausedWord.UsableRests"/> exactly as the
    /// game's loader validates them, and read by the rating as DIVIDERS: the word is judged in the
    /// stretches it is sung in rather than as one span with the rests folded in as free time. Only a
    /// map carrying rests moves for this reason. The pace figures deliberately do NOT read them (a
    /// rest inside a word still counts as singing time, as in the game).</para>
    ///
    /// <para>FOURTH, A PARSER FIX THAT RIDES THE SAME SWEEP. <see cref="LyricTiming"/> read a
    /// word's <c>syllables</c> as bare numbers, a shape no writer produces, so every stored map the
    /// aligner or the editor subdivided was rated here WITHOUT its boundaries while the client read
    /// them. It now reads the <c>start_ms</c> of each syllable object as the game does, so those maps
    /// move onto the client's figure.</para>
    ///
    /// <para>All six star columns and every cell of the <c>beatmaps.ratings</c> matrix move, and so
    /// does <c>target_wpm</c>, so <see cref="PaceBackfill"/> re-rates the whole catalogue at boot and
    /// stamps <c>pp_version = 0</c> on every score of every row it rewrites, exactly as at v21.
    /// <c>wpm</c>, the counts, the curve columns and <c>skippable_s</c> are untouched in arithmetic.
    /// NO COLUMN IS ADDED OR CHANGED, so no migration comes with it. <c>PerformancePoints.VERSION</c>
    /// stays at 24: the pp FORMULA does not move, and the new ratings and difficult-character counts
    /// reach it through the matrix.</para>
    ///
    /// <para>v23 = THE PACE FIGURES CHANGE SHAPE AGAIN (PR 3, mirrored from the game's
    /// <c>LyricPaceStatistics</c> and <c>LyricWpmCurve</c>). Three things move, and none of them is a
    /// star rating.</para>
    ///
    /// <para>FIRST, THE WHOLE-MAP AVERAGE. A pause is no longer counted whole up to a threshold and
    /// dropped whole beyond it (v21's <c>break_min_ms</c>): every pause, between two words, inside a
    /// word (its authored <see cref="WordPause"/> rests, which the pace now reads), and between two
    /// lines, is CHARGED up to <see cref="max_pause_ms"/> of playback time
    /// (<see cref="chargedLineMs"/>), and the final line contributes no silence after its vocal end.
    /// Lines are walked in start order, and the cap is one second AT THE RATE, so a rate is
    /// recomputed rather than multiplied. <c>beatmaps.wpm</c> moves on nearly every map, and
    /// <c>target_wpm</c> with it wherever the floor at the average binds.</para>
    ///
    /// <para>SECOND, THE CURVE. <see cref="LyricWpmCurve"/> drops its 30-cell rolling window for the
    /// shipped SR axis's own window, at least <see cref="LyricWpmCurve.WINDOW_SECONDS"/> seconds and
    /// <see cref="LyricWpmCurve.MIN_WINDOW_CELLS"/> cells, and fills every graph bar from a centered
    /// window of its own. <c>peak_wpm</c>, <c>peak_cpm</c> and every point of <c>wpm_curve</c>
    /// move.</para>
    ///
    /// <para>THIRD, NOTHING ELSE. The counts, <c>skippable_s</c>, <c>lyrics</c>, all six star columns
    /// and every cell of the <c>beatmaps.ratings</c> matrix rewrite byte-identically (the rating reads
    /// none of these figures, and <c>PausedWord</c>'s new cell-rule parameter defaults to the rule the
    /// server always used). The sweep still stamps <c>pp_version = 0</c> on every score of every row it
    /// rewrites, so the score table reprices at the next boot TO IDENTICAL VALUES, as at v15 and v18.
    /// No column is added, so no migration comes with it, and <c>PerformancePoints.VERSION</c> stays
    /// where it is.</para>
    ///
    /// <para>v24 = ONLY THE MAPPER SUBDIVIDES (backlog 363, mirrored from the game's
    /// <c>LyricDifficulty</c> and <c>ChunkedEndurance</c>, whose difficulty calculator moves to
    /// version 5 in the same change). The engine no longer syllabifies a word at gameplay: a word
    /// with no authored boundary and no usable pause plays as ONE group spanning its unit, and the
    /// rating follows it. <see cref="LyricDifficulty.NaturalSyllables"/> returns 1 for such a word
    /// (0 still for a token the syllabifier refuses), so <c>PressIntervals</c> reads it as one
    /// segment and <c>ChunkedEndurance.JudgementWindows</c> counts one window for it. The
    /// syllabifier now runs once, at the CLIENT's import, and reaches this server as ordinary
    /// stored <c>syllables</c> objects plus <c>split_chars</c>, which <see cref="LyricTiming"/>
    /// already parses; the server still never reads pipes. Stored maps are NOT migrated: an
    /// unsubdivided word in a stored blob simply rates as one segment from this version on.
    /// All six star columns and every cell of the <c>beatmaps.ratings</c> matrix can move (a map
    /// the aligner subdivided barely moves; one with no subdivision at all drops), so
    /// <see cref="PaceBackfill"/> re-rates the whole catalogue at boot and stamps
    /// <c>pp_version = 0</c> on every score of every row it rewrites, and <see cref="PpBackfill"/>
    /// reprices them in the same boot, exactly as at v21. The pace figures, the counts, the curve
    /// columns and <c>skippable_s</c> are untouched. No column is added, so no migration comes with
    /// it. <c>PerformancePoints.VERSION</c> stays at 24: this is a rating-only change (the
    /// precedent of v17 and v21), and the pp FORMULA does not move.</para>
    ///
    /// <para>v26 = SPACES THAT PUNCTUATION PRODUCES ARE COUNTED (PR 35, mirrored from the game's
    /// <c>LyricDifficulty.BuildWords</c> and <c>LyricWpmCurve.DefaultTargets</c>, whose difficulty
    /// calculator moves to version 7 in the same change). Without Literate the rating no longer gives
    /// each authored word one trailing space when another word follows on its line: it projects the
    /// WHOLE line through <see cref="Typeability.ProjectDefault"/> and charges every surviving space,
    /// hyphen breaks included ("W-O-R-D" plays as "w o r d", four keypresses of gap rather than none),
    /// to the authored word it sits in, a punctuation-only token's gap going to the played word before
    /// it. Literate keeps the authored-gap rule. The curve lays each hyphen that survives the
    /// projection down as a SPACE cell at an interpolated slot between its neighbours. So all six star
    /// columns, every cell of the <c>beatmaps.ratings</c> matrix, <c>target_wpm</c> (read off the
    /// rating's envelope arm) and <c>peak_wpm</c>, <c>peak_cpm</c> and <c>wpm_curve</c> can move on
    /// any map with a hyphen, or with a run of authored spaces or a punctuation-only token; a
    /// hyphen-free, mark-free map rates and graphs byte-identically. <c>wpm</c>, the counts and
    /// <c>skippable_s</c> are untouched: <see cref="PaceStatistics"/> already split the projected
    /// stream. <see cref="PaceBackfill"/> re-rates the catalogue at boot and stamps
    /// <c>pp_version = 0</c> on every score of every row it rewrites, and
    /// <c>PerformancePoints.VERSION</c> bumps to 26 in the same change so even an unmoved row is
    /// repriced under the new stamp. No column is added, so no migration comes with it.</para>
    ///
    /// <para>v27 = TARGET WPM MOVES ONTO THE CHUNKED AXIS AND THE ENVELOPE MODEL IS DELETED (mirrored
    /// from the game's <c>LyricDifficulty</c>, <c>LyricPaceStatistics</c>, <c>ChunkedEndurance</c>
    /// and <c>RhythmicComplexity</c>, whose difficulty calculator moves to version 8 in the same
    /// change). <c>target_wpm</c> is no longer read off the envelope arm's schedule scan (1.36 s, then
    /// 1.5 to 60 s on the 50 ms grid, against that arm's own capability curve). It is
    /// <see cref="LyricDifficulty.TargetWpm"/>: the fastest window by raw speed among the chunked
    /// axis's own overlapping windows (1.5 s doubling up to 60.75 s, tried at every 375 ms sample's
    /// start, centre and end) against that axis's capability curve, still re-expressed at
    /// <c>LyricDifficulty.TargetWindowSeconds</c>, still gated at
    /// <c>LyricDifficulty.MinimumWindowChars</c> and still floored at the whole-map average. So
    /// <c>target_wpm</c> moves by a few percent either way on most maps, wherever the floor does not
    /// bind. NOTHING ELSE MOVES: all six star columns, every cell of the <c>beatmaps.ratings</c>
    /// matrix, <c>wpm</c>, the counts, the curve columns and <c>skippable_s</c> rewrite
    /// byte-identically, because the deleted arm fed none of them. <see cref="PaceBackfill"/> revisits
    /// every row at boot and stamps <c>pp_version = 0</c> on every score of every row it rewrites, so
    /// <see cref="PpBackfill"/> reprices the score table TO IDENTICAL VALUES, as at v15, v18 and v23.
    /// No column is added, so no migration comes with it, and <c>PerformancePoints.VERSION</c> stays
    /// at 26.</para>
    ///
    /// <para>v28 = PR 43: THE STAR RATING IS RETUNED FOR EVERY MAP, AND POLYGLOT IS RATED (mirrored
    /// from the game's <c>LyricDifficulty</c>, <c>ChunkedEndurance</c>, <c>TypabilityIndex</c> and
    /// <c>TypabilityModel</c>, whose difficulty calculator moves from version 8 to 17 in the same
    /// change). Four things move the stored ratings. A line's typability z now clamps to
    /// <c>[-5, 3]</c> instead of <c>[-3, 3]</c>; a line with no known character bigram is scored again
    /// with its punctuation removed (<c>TypabilityModel.meanBigramFrequency</c>), so a
    /// punctuation-separated letter run ("F. (F) B.") gets a reading; the whole map earns a final
    /// <c>1 + max(0, -meanZ) / 100</c> (<c>LyricDifficulty.WholeMapTypabilityMultiplier</c>) when its
    /// typability applies, Literate included; and under Literate each shifted SYMBOL pays its own
    /// Shift surcharge unless it repeats the symbol before it (capitals still share one held Shift).
    /// All six star columns, every cell of the <c>beatmaps.ratings</c> matrix and <c>target_wpm</c>
    /// can move. THE MATRIX ALSO GAINS ITS POLYGLOT HALF (schema 2): on a map that records originals,
    /// the <see cref="PolyglotSummary"/> a Polyglot play is judged on and, where the game can rate the
    /// mod, eighteen cells on the two Polyglot streams. No column is added (both live inside
    /// <c>ratings</c>), so no migration comes with it. <see cref="PaceBackfill"/> re-rates the whole
    /// catalogue at boot and stamps <c>pp_version = 0</c> on every score of every row it rewrites, and
    /// <c>PerformancePoints.VERSION</c> bumps to 27 in the same change (the combo maximum a Japanese
    /// Polyglot play is clamped to).</para>
    ///
    /// <para>v29 = WORD OBJECTS: each hold's release is credited. A map without holds rates as at
    /// v28. pp is unchanged.</para>
    ///
    /// <para>v30 = THE REPETITION CUT (<c>LyricDifficulty.RepetitionMultiplier</c>, mirrored from the
    /// game, whose difficulty calculator moves to version 18): a short map that types the same few
    /// lyrics over and over loses up to a quarter of its rating, by the same share in every cell of
    /// the matrix. Every other map rates as at v29, and <c>target_wpm</c> and the difficult characters
    /// do not move. The pp formula is unchanged: <see cref="PaceBackfill"/> stamps
    /// <c>pp_version = 0</c> on the scores of every row it rewrites, so they reprice on the new
    /// ratings. No column is added, so no migration comes with it.</para>
    ///
    /// <para>v31 = a hold rates as its key pressed every half beat (the BPM at its start) instead of a
    /// release. A map without holds rates as at v30. pp is unchanged.</para>
    ///
    /// <para>v32 = a Japanese word's reading follows the mapper's romaji (持ち under "mochi" was read じち after
    /// 力), so the Polyglot cells and the Polyglot combo of some Japanese maps move, and with them the pp of the
    /// Polyglot plays there. Nothing else does. The pp formula is unchanged.</para>
    ///
    /// <para>v33 = a Japanese caption that only some of its words are linked to is filled in, and a cut inside a
    /// kanji's reading is no longer put at that kanji's start (PR 15). As at v32 only the Polyglot cells, counts and
    /// combo of some Japanese maps move, and the pp of the Polyglot plays there. The pp formula is unchanged.</para>
    ///
    /// <para>v34 = PR 69 (the game's difficulty calculator moves to version 20). How easy a line's text is
    /// to type comes from a model trained on real keystrokes (<c>TypabilityModel</c>), the Polyglot
    /// streams included. The rhythm is read from every press, breaks reset it. A repeated chunk of lyrics
    /// counts for less where it repeats, which replaces v30's whole-map repetition cut. A freestyle slot
    /// counts by the pattern it makes with the others. A hold rates by letting go of it in time instead of
    /// as its key pressed every half beat (v31): a short one costs more than a long one, and so does one the
    /// next key follows closely, whatever the BPM. Every rating can move, <c>target_wpm</c> too, and each
    /// cell of <c>beatmaps.ratings</c> gains the map's unique memorizable characters (<c>uc</c>), so no
    /// migration comes with it. <c>PerformancePoints.VERSION</c> bumps to 28 in the same change.</para>
    ///
    /// <para>v35 = the reading of a Japanese word is divided over its characters between syllables only (今日 was
    /// き and ょう, which "kyou" could not type). As at v32 only the Polyglot cells, counts and combo of the
    /// Japanese maps with such a word move, and the pp of the Polyglot plays there. The pp formula is unchanged.</para>
    ///
    /// <para>v36 = PR 73 (the game's difficulty calculator moves to version 21). A line break costs one
    /// character unless the pause after it is longer than 1.8 seconds, and how easy a word is to type is read
    /// across it, so splitting a lyric over more lines no longer changes its rating. Repeated text, the length
    /// bonus, easy text and hard parts late in a map are weighed again, a hold's end merges with the next key
    /// gradually, and Hard Rock adds stars by the timing windows it adds. The difficult characters (<c>dc</c>)
    /// count every character by how hard its part of the map is. Every rating can move, and no migration comes
    /// with it. <c>PerformancePoints.VERSION</c> bumps to 29 in the same change.</para>
    ///
    /// <para>The paragraph below is now SPENT HISTORY, kept because it explains what v9 dragged
    /// along with it. It was NOT bumped for the punctuation change (backlog 59) at the time. The
    /// arithmetic now
    /// runs on <see cref="Typeability.ToDefaultStream"/> of each line rather than the line itself,
    /// which is a no-op (bar case, which no count sees) for any text carrying no hyphen and no
    /// mark. Every blob the game's own encoder wrote holds exactly such text, because the old
    /// normalizer stripped the marks before they were ever stored. Blobs the .osz conversion tool
    /// produced re-emit the ALIGNER's raw line objects, which do carry marks, so re-parsing those
    /// would now yield punctuated lines and different word/cell counts. Leaving VERSION alone is
    /// what kept the backfill away from them: existing rows were not touched, and only a re-upload
    /// re-derived. v9 is that moment, so no deferral remains.</para>
    /// </summary>
    public const int VERSION = 36;

    /// <summary>
    /// Typeable cells per word, the typing-test convention. Same 5 as the game's
    /// <c>LyricPaceStatistics.CHARS_PER_WORD</c> and <c>TypingEngine.LiveRollingWpm</c>, and as
    /// <see cref="LyricWpmCurve.CHARS_PER_WORD"/> next door; all of them must agree or the map's
    /// advertised pace stops meaning what the HUD shows.
    /// </summary>
    public const double CHARS_PER_WORD = 5.0;

    // LyricPaceStatistics.cs: guards degenerate data from exploding the rate.
    private const double min_line_window_ms = 500;

    /// <summary>
    /// LyricPaceStatistics.cs: the most playback time one pause is charged (v23). Every pause counts
    /// up to this and no further, so a breath carries its whole weight and an instrumental cannot
    /// dominate the denominator.
    /// </summary>
    private const double max_pause_ms = 1000;

    /// <summary>
    /// LyricPaceStatistics.cs: whether a target below the whole-map average is raised to it, the
    /// lab's own presentation rule (its <c>paceFloorTarget</c>), and it is ON.
    ///
    /// <para>WHY IT NEEDS A RULE AT ALL. The two figures answer different questions, the target
    /// being the pace of the map's hardest window and the average the pace of the whole song, and on
    /// most maps the target is comfortably the higher of the two. On a map whose hardest stretch is
    /// SLOWER than its relentless average they invert, and the figure presented as "the pace this
    /// map asks for" comes out below the pace the map already demands everywhere. Raising the target
    /// to the average whenever the average is the higher of the two removes the contradiction.</para>
    ///
    /// <para>DISPLAY ONLY, like both figures: no rating reads either one, so this moves no star. A
    /// map with no qualifying window at all reads its average here rather than the 0 the model
    /// returned, since every positive average is above it.</para>
    /// </summary>
    private const bool pace_floor_target = true;

    /// <summary>
    /// LyricPaceStatistics.chargedLineMs: sung time in a line, with each gap and authored word rest
    /// capped separately at <paramref name="pauseCapMs"/>. A line without unit timings has no known
    /// internal pauses, so its vocal span is charged whole. All times here are authored
    /// milliseconds; the cap is scaled to the playback clock by the caller.
    /// </summary>
    private static double chargedLineMs(LyricLine line, double pauseCapMs)
    {
        double lineEnd = Math.Max(line.StartTime, line.SingEndTime);

        if (line.Units.Count == 0)
            return lineEnd - line.StartTime;

        double charged = 0;
        double cursor = line.StartTime;

        foreach (TimedUnit unit in line.Units.OrderBy(u => u.StartTime))
        {
            double start = Math.Clamp(unit.StartTime, line.StartTime, lineEnd);
            double end = Math.Clamp(unit.EndTime, start, lineEnd);

            if (start > cursor)
                charged += Math.Min(start - cursor, pauseCapMs);

            double sungStart = Math.Max(start, cursor);

            if (end > sungStart)
            {
                charged += end - sungStart;
                double restCursor = sungStart;

                foreach (WordPause rest in unit.Pauses.OrderBy(p => p.StartTime))
                {
                    double restStart = Math.Clamp(Math.Max(rest.StartTime, restCursor), sungStart, end);
                    double restEnd = Math.Clamp(rest.EndTime, restStart, end);
                    charged -= Math.Max(0, restEnd - restStart - pauseCapMs);
                    restCursor = restEnd;
                }
            }

            cursor = Math.Max(cursor, end);
        }

        if (lineEnd > cursor)
            charged += Math.Min(lineEnd - cursor, pauseCapMs);

        return charged;
    }

    /// <param name="AverageCpm">
    /// The WHOLE-MAP rate: total typeable cells over the sung spans plus up to
    /// <see cref="max_pause_ms"/> of playback time for each pause between words, inside words and
    /// between lines (<see cref="chargedLineMs"/>). A line contributes time in proportion to how long
    /// it is sung rather than one vote. Stored as
    /// <c>beatmaps.wpm</c> (over <see cref="CHARS_PER_WORD"/>).
    /// </param>
    /// <param name="LineAverageCpm">
    /// Mean of the per-line (typeable cells / boundary window) rates: one vote per counted line,
    /// with the pause that follows each line inside that line's own window. This is what
    /// <paramref name="AverageCpm"/> used to be, kept as the companion figure the whole-map rate is
    /// read against, and it has NO COLUMN of its own: no surface stores or prints it yet, and the
    /// mirror carries it because the game does.
    /// </param>
    /// <param name="TargetWpm">
    /// The pace to SUSTAIN: the map's hardest window BY RAW SPEED, re-expressed as the WPM an
    /// equally demanding <c>LyricDifficulty.TargetWindowSeconds</c> stretch would ask for, stored as
    /// <c>beatmaps.target_wpm</c> (033_target_wpm.sql). It is <see cref="LyricDifficulty.TargetWpm"/>,
    /// read off the chunked axis's own timeline and window family, so the figure the website prints
    /// and the figure song select prints are one computation rather than two kept in step by hand.
    ///
    /// <para>The window is chosen on the AUTHORED density with typability, the judgement-window
    /// premium and the rhythm boost left out of BOTH the choice and the conversion, which is what
    /// stops the figure moving when any of them does; it can therefore name a different window from
    /// the one the rating weighs most. DISPLAY ONLY: nothing here feeds a rating.</para>
    ///
    /// <para>FLOORED at <paramref name="AverageCpm"/> over <see cref="CHARS_PER_WORD"/> (see
    /// <see cref="pace_floor_target"/>), so a map whose hardest window is slower than its own
    /// whole-map pace reports the average instead of a target below it, and a map with no
    /// qualifying window at all, which the model prices at 0, reports its average for the same
    /// reason. 0 for a map with no counted line, which is the only row the column is NULL on for
    /// arithmetic reasons.</para>
    /// </param>
    /// <param name="DifficultyRating">Stars from <see cref="LyricDifficulty"/> (no-mod baseline).</param>
    /// <param name="FreestyleCellCount">
    /// The map's FREESTYLE slots, i.e. cells with a deadline and no letter
    /// (<see cref="Typeability.IsFreestyle"/>), stored as <c>beatmaps.freestyle_cell_count</c>
    /// (031_freestyle_cell_count.sql). It was a SUBSET of <paramref name="TypeableCellCount"/> from
    /// v6 to v20; since v21 the pace counts <see cref="Typeability.IsTypeable"/> rather than
    /// <see cref="Typeability.IsCell"/>, so a slot is no longer in that count and this is an
    /// ADDITION to it. 0 on every map without a line flagged <c>"freestyle": true</c>, which is
    /// nearly all of them, and the number the star rating prices at a quarter each since v16
    /// (<see cref="LyricDifficulty"/>).
    /// </param>
    public readonly record struct PaceStatistics(
        double AverageCpm,
        int TypeableCellCount,
        int WordCount,
        double DifficultyRating,
        int FreestyleCellCount,
        double TargetWpm,
        double LineAverageCpm = 0)
    {
        /// <summary>
        /// <see cref="LineAverageCpm"/> over <see cref="CHARS_PER_WORD"/>: the unweighted mean of
        /// the per-line rates, the figure <see cref="AverageWpm"/> replaced at v21.
        /// </summary>
        public double LineAverageWpm => LineAverageCpm / CHARS_PER_WORD;

        /// <summary>
        /// <see cref="AverageCpm"/> over <see cref="CHARS_PER_WORD"/>. DERIVED rather than
        /// accumulated in its own sum, mirroring the game, so the two figures cannot drift apart by
        /// so much as a rounding step whatever the map does.
        /// </summary>
        public double AverageWpm => AverageCpm / CHARS_PER_WORD;

        /// <summary>
        /// Typeable cells per word over the WHOLE map (<see cref="TypeableCellCount"/> /
        /// <see cref="WordCount"/>), inter-word spaces included because the 5 in
        /// <see cref="CHARS_PER_WORD"/> counts them too: a "word" in a typing test is five
        /// keystrokes, and the space after a word is a keystroke. This is the number the old
        /// CPM:WPM ratio encoded implicitly; 0 for a map with no words, rather than a NaN the set
        /// page would print.
        ///
        /// <para>A map total, not a mean of per-line ratios, so it is the length of the average word
        /// the player types rather than the average of the lines' averages. WPM and CPM instead
        /// divide the map's cell total by its sung spans and capped pauses.</para>
        /// </summary>
        public double AverageCharsPerWord => WordCount == 0 ? 0 : (double)TypeableCellCount / WordCount;
    }

    /// <summary>
    /// The pace figures for <paramref name="lines"/> (LyricPaceStatistics.Compute).
    ///
    /// <para><paramref name="literate"/> selects the cell stream, exactly as the game's
    /// <c>TypingLine.FromLyricLine</c> does for the engine: off (the default) is
    /// <see cref="Typeability.ToDefaultStream"/>, the play everyone shares and the one every stored
    /// column is computed on; on is the authored text, where every supported punctuation mark is a
    /// typed cell of its own and a hyphen is no longer a word break. The game reads the Literate
    /// stream for the surfaces that display a beatmap converted with the selected mods; the server
    /// stores only the default stream and calls this with the defaults, and carries the parameter
    /// so the mirror can be held against the game at every stream and rate.</para>
    /// </summary>
    /// <param name="rate">
    /// The CLOCK the map is read at: 1 for no rate mod, 1.5 for DoubleTime, 0.75 for HalfTime. The
    /// pause cap is one second at this playback rate, so the whole-map average is recomputed rather
    /// than simply scaled; the TARGET is recomputed too, because the fixed reading duration it is
    /// re-expressed at is a duration the faster clock also shortens, so it goes back through the
    /// difficulty model at this rate rather than being multiplied. <see cref="PaceStatistics.DifficultyRating"/> stays the NO-MOD baseline whatever
    /// either parameter says: it is the stored <c>difficulty_rating</c>, and the rated variants live
    /// in <c>beatmaps.ratings</c>.
    /// </param>
    /// <param name="beatLengthAt">The map's beat length at a beatmap time, which paces its holds in the target and the rating.</param>
    public static PaceStatistics Compute(IReadOnlyList<LyricLine> lines, bool literate = false, double rate = 1, Func<double, double>? beatLengthAt = null)
    {
        int totalCells = 0;
        int totalWords = 0;
        int totalFreestyle = 0;
        int lineCount = 0;
        double cpmSum = 0;

        // The whole-map denominator: sung spans plus capped pauses, in playback-rate milliseconds
        // for the cap and authored milliseconds for everything else, accumulated line by line.
        double chargedMs = 0;
        double pauseCapMs = max_pause_ms * rate;
        double? previousVocalEnd = null;

        foreach (var line in lines.OrderBy(l => l.StartTime))
        {
            // Cell arithmetic mirrors TypingLine.FromLyricLine: every typeable char is a
            // cell, plus one typeable space cell per token gap.
            //
            // The DEFAULT stream unless the caller opted into the Literate one, and every stored
            // column is the default: a map's pace has to be the pace of the play everyone shares,
            // not of the harder Literate variant, and it has to stay comparable with every figure
            // computed before punctuation existed. For a hyphen-free, mark-free line, which is every
            // line of every blob written before then, ToDefaultStream is exactly ToLowerInvariant,
            // and case cannot change a count. The Literate path is the authored text, where a mark
            // is a typed cell and a hyphen keeps its word together, so both the cell total and the
            // word total move with the mod.
            string[] tokens = (literate ? line.RawText : Typeability.ToDefaultStream(line.RawText)).Split(' ');

            int cells = tokens.Length - 1;
            int words = 0;
            int freestyle = 0;

            foreach (string token in tokens)
            {
                int typeable = 0;

                foreach (char ch in token)
                {
                    // TYPING, not mere keypresses (v21): a freestyle slot takes any key, so no map
                    // can ask for a particular speed in one. IsCell would count them, which is what
                    // v6 to v20 did; IsTypeable does not, and the pace figure is about the speed the
                    // map actually demands. Under Literate a supported mark is demanded too, so it
                    // counts exactly as the engine makes it a typed cell.
                    if (Typeability.IsTypeable(ch) || (literate && Typeability.IsPunctuation(ch)))
                        typeable++;

                    // And the slots are counted separately, as an ADDITION to the cell count since
                    // the line above stopped including them: beatmaps.freestyle_cell_count says how
                    // much of the map is cells with a deadline and no letter, which is what the star
                    // rating prices at a quarter each (v16). Counted here, on the same walk over the
                    // same default stream every other per-map stat is measured on, so it cannot end
                    // up describing a different text from the one the counts above describe.
                    if (Typeability.IsFreestyle(ch))
                        freestyle++;
                }

                cells += typeable;

                if (typeable > 0)
                    words++;
            }

            if (cells <= 0)
                continue;

            double windowMinutes = Math.Max(line.EndTime - line.StartTime, min_line_window_ms) / 60000.0;

            // WPM is not accumulated here: it is CPM / CHARS_PER_WORD by definition (see
            // PaceStatistics.AverageWpm), so a second sum could only introduce a way for the two to
            // disagree. The word COUNT is still accumulated, because AverageCharsPerWord needs it.
            double lineCpm = cells / windowMinutes;

            // Count the pause since the previous vocal end, then this line's sung spans and capped
            // internal gaps. The final line contributes no silence after its vocal end.
            if (previousVocalEnd.HasValue)
                chargedMs += Math.Min(Math.Max(0, line.StartTime - previousVocalEnd.Value), pauseCapMs);

            chargedMs += Math.Max(chargedLineMs(line, pauseCapMs), min_line_window_ms);
            previousVocalEnd = Math.Max(previousVocalEnd ?? line.StartTime, Math.Max(line.StartTime, line.SingEndTime));

            cpmSum += lineCpm;

            totalCells += cells;
            totalWords += words;
            totalFreestyle += freestyle;
            lineCount++;
        }

        if (lineCount == 0)
            return default;

        double averageCpm = chargedMs > 0 ? totalCells * 60000.0 * rate / chargedMs : 0;

        // THE TARGET. Read from the difficulty model, which is where the window family, the
        // density prefix and the capability curve live: this file has no second copy of the scan, so
        // the figure the set page prints and the figure song select prints are the same computation
        // rather than two that have to be kept in step by hand. Typability, the judgement windows and
        // the rhythm are left out of it by construction (see PaceStatistics.TargetWpm).
        //
        // Guarded rather than thrown, exactly as the game guards it: a map too long for the model
        // (30 minutes at the read rate) still has a perfectly good average, and dropping the target
        // is a better answer for a metadata strip than refusing to ingest the map at all.
        double targetWpm = 0;

        try
        {
            // Read AT THE RATE, because the model's own scan is what "the SR algorithm's target"
            // means: a faster clock does not merely scale the figures it finds, it moves the reading
            // durations (the timeline is binned in REAL milliseconds) and can therefore name a
            // different window. Scaling the rate-1 target would answer a different question.
            targetWpm = LyricDifficulty.TargetWpm(lines, rate, literate, beatLengthAt);
        }
        catch (InvalidOperationException)
        {
            targetWpm = 0;
        }

        if (pace_floor_target && averageCpm / CHARS_PER_WORD > targetWpm)
            targetWpm = averageCpm / CHARS_PER_WORD;

        return new PaceStatistics(
            averageCpm,
            totalCells,
            totalWords,
            LyricDifficulty.Compute(lines, beatLengthAt: beatLengthAt),
            totalFreestyle,
            targetWpm,
            cpmSum / lineCount * rate);
    }
}
