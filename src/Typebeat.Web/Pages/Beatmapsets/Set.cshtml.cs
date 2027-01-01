using System.Globalization;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Ops;
using Typebeat.Web.Packages;
using Typebeat.Web.Packages.Lyrics;
using Typebeat.Web.Scoring;
using Typebeat.Web.Social;
using Typebeat.Web.Songs;

namespace Typebeat.Web.Pages.Beatmapsets;

/// <summary>
/// Beatmapset page (/beatmapsets/{id}): cover header with scrim, stats box, plain-text
/// description, tags, the global leaderboard (top 50 best-per-user, podium for #1),
/// rendered only on 'ranked' and 'loved' sets; anything else shows a "unlocks when ranked" note
/// instead; and, below the leaderboard, the selected difficulty's lyrics (beatmaps.lyrics, hidden
/// when empty).
/// POST handlers: Favourite (toggle + denormalized counter bump), Report (reports table),
/// Description (owner/reviewer edit of the set's plain-text description), Comment and
/// DeleteComment (the comments section below the lyrics, backlog 295),
/// Invite, Accept and EndCollaborator (the players its difficulties are given to),
/// and the reviewer-only Rank/Unrank pair (pending ⇄ ranked; a Rank also carries the set's honest
/// pending-era plays onto its board and prices its loved-era ones in the same request, backlog 352)
/// and Love/Unlove pair (pending|wip|unranked → loved → intended_status). A 'wip' set cannot be
/// ranked until its mapper re-submits it as Pending, but it can be loved, as on osu-web (backlog 476).
/// Song, reviewer-only too, changes the song the map is of (<see cref="SongReview"/>).
/// Hidden sets are visible to their owner only. Removed sets 404 for the public but stay
/// viewable by their owner and by admins (the owner's profile deliberately lists them, and a
/// DMCA'd mapper deserves to see the Removed pill instead of a dead link; the download
/// endpoint already granted the owner the same access). A set its mapper deleted (backlog 533) 404s
/// for everyone but admins, who get its Restore button.
///
/// <para>Backlog 366: this page is NOT output-cached (an anonymous view renders the report form,
/// whose antiforgery token is per visitor; owner decision 2026-10-01). The "report" rate-limit
/// policy is attached to the whole page because Razor Pages handlers share one endpoint; the
/// policy itself counts only the Report POST.</para>
/// </summary>
[EnableRateLimiting(RateLimits.Report)]
public sealed class SetModel(Db db, BeatmapsetReview review, BeatmapsetDeletion deletion, SongReview songs, IConfiguration config) : TypebeatPageModel
{
    public long MetadataRevision { get; private set; }
    public int PackageRevision { get; private set; }
    public bool CanEditMetadata => CurrentUser?.CanReviewMaps == true && Endpoints.BeatmapsetEndpoints.IsPublished(Set.Status);

    public async Task<IActionResult> OnPostMetadataAsync(long id, long metadataRevision, int packageRevision,
        string? title, string? artist, string? titleUnicode, string? artistUnicode, string? source,
        string? tags, Dictionary<long, string>? difficultyNames)
    {
        if (CurrentUser?.CanReviewMaps != true) return NotFound();
        if (!ModelState.IsValid) return BadRequest("Invalid metadata fields");
        var result = await BeatmapMetadataEditor.SaveAsync(db, id, CurrentUser.Id, metadataRevision, packageRevision,
            title, artist, titleUnicode, artistUnicode, source, tags, difficultyNames, HttpContext.RequestAborted);
        if (result == BeatmapMetadataEditor.Result.NotFound) return NotFound();
        if (result == BeatmapMetadataEditor.Result.Invalid) return BadRequest("Not saved: a field is empty or too long");
        if (result == BeatmapMetadataEditor.Result.Conflict)
            return new ContentResult { StatusCode = 409, Content = "please reload the page" };
        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);
        long ownerId = await conn.ExecuteScalarAsync<long>("SELECT owner_id FROM beatmapsets WHERE id=@id", new { id });
        await HttpContext.RequestServices.GetRequiredService<CacheEviction>().AfterSetChangedAsync(id, ownerId);
        return Redirect($"/beatmapsets/{id}?saved=metadata");
    }

    private const int max_report_reason_length = 4000;

    public SetDetails Set { get; private set; } = null!;

    /// <summary>Every difficulty in the set, hardest first (drives the difficulty selector).</summary>
    public IReadOnlyList<DiffStats> Diffs { get; private set; } = [];

    /// <summary>The selected difficulty (?diff=, else the hardest); its stats + leaderboard show.</summary>
    public DiffStats? Diff { get; private set; }
    public IReadOnlyList<ScoreRow> Scores { get; private set; } = [];

    /// <summary>Which board is shown: "ranked" (default) or "unranked" (passed plays that used an
    /// unranked mod / non-default rate, so they never reached the ranked board). Toggled by ?board=.</summary>
    public string Board { get; private set; } = "ranked";

    /// <summary>Set by the post-report redirect (?reported=1) to swap the form for a thanks note.</summary>
    public bool Reported { get; private set; }

    /// <summary>Set by the post-edit redirect (?saved=description): the edit box's saved note.</summary>
    public bool DescriptionSaved { get; private set; }

    /// <summary>Set by the description PRG when the posted text was over budget: rejected, not
    /// truncated (the Settings bio rule), so the note has to say nothing was saved.</summary>
    public bool DescriptionTooLong { get; private set; }

    /// <summary>The comments section's inline notice: "slow" (rate limited) or "long" (over
    /// budget, rejected). Null renders nothing.</summary>
    public string? CommentFlag { get; private set; }

    /// <summary>
    /// This page of the set's comments and the danmu on its difficulties, mixed and oldest first (?comments_after= keyset
    /// cursor, <see cref="CommentThread"/>).
    /// </summary>
    public IReadOnlyList<CommentThread.Entry> CommentList { get; private set; } = [];

    /// <summary>Live visible comments on the whole set (the section heading's count, which leaves the danmu out).</summary>
    public int CommentCount { get; private set; }

    public bool HasMoreComments { get; private set; }

    /// <summary>The ?diff= this request actually asked for (0 when it didn't, or asked for a
    /// difficulty that is not in this set), so <see cref="BuildUrl"/> preserves only what the
    /// visitor chose rather than pinning the default into every link.</summary>
    private long requestedDiff;

    /// <summary>Owner or reviewer: whether the description edit box renders. The POST handler is
    /// the boundary (its UPDATE carries the same predicate); this is just honesty about it.</summary>
    public bool CanEditDescription
        => CurrentUser is not null && (CurrentUser.Id == Set.OwnerId || CurrentUser.CanReviewMaps);

    /// <summary>What this viewer may see of the set's collaborators: its owner all of them, anyone else their own rows.</summary>
    public IReadOnlyList<Collaborators.Row> CollaboratorRows { get; private set; } = [];

    /// <summary>Whether this reviewer worked on the map, so may not judge it (<see cref="Collaborators.InvolvedSql"/>).</summary>
    public bool Involved { get; private set; }

    /// <summary>Why the invite just posted was refused.</summary>
    public string? InviteError { get; private set; }

    // What the refused invite asked for, filled back in so a retry goes to the same difficulty.
    public long InviteBeatmapId { get; private set; }
    public string? InviteUsername { get; private set; }

    /// <summary>Who the selected difficulty is "mapped by" besides the set's mapper.</summary>
    public IReadOnlyList<Collaborators.Row> DiffMappers { get; private set; } = [];

    public bool CanInvite => Diffs.Count > 0 && Collaborators.MayInvite(config, Set.OwnerId, Set.Status, CurrentUser?.Id);

    /// <summary>Whether the delete form takes the report form's place: the mapper, on a map they may still delete.</summary>
    public bool CanDelete => CurrentUser?.Id == Set.OwnerId && BeatmapsetDeletion.IsDeletable(Set.Status);

    public bool CanRestore => CurrentUser?.IsAdmin == true && Set.Status == "deleted";

    /// <summary>Whether this viewer may delete this comment: its author, the set's owner, or a
    /// reviewer. Mirrors <see cref="BeatmapsetComments.SoftDeleteAsync"/>'s WHERE clause.</summary>
    public bool CanDeleteComment(CommentRowModel comment)
        => CurrentUser is not null
           && (comment.UserId == CurrentUser.Id || Set.OwnerId == CurrentUser.Id || CurrentUser.CanReviewMaps);

    /// <summary>
    /// Set-page URL preserving the visitor's diff/board choices; the comments cursor only when
    /// paging (the listing's BuildUrl shape). The caller appends #comments where it wants the
    /// scroll.
    /// </summary>
    public string BuildUrl(CommentThread.Cursor? commentsAfter = null) => buildUrl(requestedDiff, commentsAfter);

    /// <summary>The page on another of its difficulties, on the board the visitor is on.</summary>
    public string DiffUrl(long diffId) => buildUrl(diffId, null);

    /// <summary>The browser player on this set, and on the difficulty when the visitor chose one (as the cards link it).</summary>
    public string PlayUrl
        => $"/play?set={Set.Id}" + (requestedDiff != 0 ? "&diff=" + requestedDiff.ToString(CultureInfo.InvariantCulture) : "");

    private string buildUrl(long diffId, CommentThread.Cursor? commentsAfter)
    {
        var parts = new List<string>();

        if (diffId != 0)
            parts.Add("diff=" + diffId.ToString(CultureInfo.InvariantCulture));

        if (Board != "ranked")
            parts.Add("board=" + Board);

        if (commentsAfter is { } after)
            parts.Add("comments_after=" + after.Format());

        return $"/beatmapsets/{Set.Id}" + (parts.Count > 0 ? "?" + string.Join("&", parts) : "");
    }

    public async Task<IActionResult> OnGetAsync(long id, bool reported = false, long diff = 0, string board = "ranked",
        string? comments_after = null, string? saved = null, string? description = null, string? comment = null, string? song = null)
    {
        Reported = reported;
        DescriptionSaved = saved == "description";
        DescriptionTooLong = description == "long";
        CommentFlag = comment is "slow" or "long" ? comment : null;
        Board = board == "unranked" ? "unranked" : "ranked";

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        var revisions = await conn.QuerySingleOrDefaultAsync<(long MetadataRevision, int PackageRevision)>(
            "SELECT metadata_revision, current_version FROM beatmapsets WHERE id=@id", new { id });
        MetadataRevision = revisions.MetadataRevision;
        PackageRevision = revisions.PackageRevision;

        var set = await SetQueries.DetailsAsync(conn, id, CurrentUser?.Id ?? 0);

        bool isOwner = CurrentUser?.Id == set?.OwnerId;
        bool isAdmin = CurrentUser?.IsAdmin == true;

        // Restricted mappers' sets 404 like their profiles do (owner exempt; in practice a
        // restricted owner cannot sign in, but the rule is symmetrical with the listings).
        if (set is null
            || (set.OwnerRestricted && !isOwner)
            || (set.Status == "removed" && !isOwner && !isAdmin)
            || (set.Status == "deleted" && !isAdmin)
            || (set.Status == "hidden" && !isOwner))
        {
            return NotFound();
        }

        Set = set;

        // Every difficulty in the set, hardest first. The stats box + leaderboard show one at a
        // time: the ?diff= beatmap when it belongs to this set, otherwise the hardest.
        Diffs = await SetQueries.DiffsAsync(conn, id);

        Diff = Diffs.FirstOrDefault(d => d.Id == diff) ?? Diffs.FirstOrDefault();
        requestedDiff = diff != 0 && Diff?.Id == diff ? diff : 0;

        var collaborators = await Collaborators.ListAsync(conn, id, HttpContext.RequestAborted);
        DiffMappers = collaborators.Where(r => r.Credited && r.BeatmapId == Diff?.Id).ToList();

        if (CurrentUser is not null)
        {
            CollaboratorRows = collaborators.Where(r => isOwner || r.UserId == CurrentUser.Id).ToList();
            Involved = CurrentUser.CanReviewMaps && await Collaborators.IsInvolvedAsync(conn, id, CurrentUser.Id, null, HttpContext.RequestAborted);
        }

        // Per-difficulty leaderboard: best passed score per user on the SELECTED beatmap (each
        // difficulty has its own board), with the same eligibility and ordering the game-facing
        // endpoint in ScoreEndpoints reads, both built from BeatmapLeaderboard so they cannot
        // drift. @wantRanked picks the ranked board (default) or the Unranked board: passed plays
        // stored ranked=false because they used an unranked mod or a non-default rate.
        // Only 'ranked' and 'loved' sets have boards here (a loved set's plays store ranked, so its
        // board is the ranked one; this page shows no pp on a board row at all, so "loved earns no
        // pp" needs nothing further here). Pending plays are stored unranked, and pending/unranked
        // sets render a note instead, so don't even run the query for them.
        bool wantRanked = Board == "ranked";
        if (Set.Status is "ranked" or "loved" && Diff is not null)
            Scores = await SetQueries.BoardAsync(conn, Diff.Id, wantRanked);

        if (SongReview.MayChange(CurrentUser, Involved) && Endpoints.BeatmapsetEndpoints.IsPublished(Set.Status))
            Song = await songs.LoadAsync(conn, id, song, HttpContext.RequestAborted);

        // The comments section (below the lyrics): live comments by non-delisted authors and the
        // danmu this viewer may see, mixed oldest first, keyset-paged. PageSize + 1 sentinel tells
        // us whether a show-more link renders.
        CommentCount = await BeatmapsetComments.CountAsync(conn, id, HttpContext.RequestAborted);

        var after = await CommentThread.ResolveAsync(conn, id, comments_after, HttpContext.RequestAborted);
        var thread = await CommentThread.ListAsync(
            conn, id, CurrentUser?.Id ?? 0, after, BeatmapsetComments.PageSize + 1, HttpContext.RequestAborted);

        HasMoreComments = thread.Count > BeatmapsetComments.PageSize;
        if (HasMoreComments)
            thread.RemoveAt(BeatmapsetComments.PageSize);
        CommentList = thread;

        string title = Set.DisplayTitle(preferOriginal: false), artist = Set.DisplayArtist(preferOriginal: false);
        var preview = PreviewOf(Set, Diff, named: requestedDiff != 0);
        ViewData["Title"] = preview.Title;
        ViewData["MetaDescription"] = preview.Description;
        ViewData["OgImage"] = preview.Image;
        if (requestedDiff != 0)
            ViewData["ShareUrl"] = $"{Seo.CANONICAL_ORIGIN}/beatmapsets/{id}?diff={requestedDiff.ToString(CultureInfo.InvariantCulture)}";
        // The length is the selected difficulty's, the one the stats box shows.
        ViewData["JsonLd"] = Seo.MusicRecordingJsonLd(
            Seo.CanonicalUrl($"/beatmapsets/{id}"), title, artist, ViewData["OgImage"] as string,
            Diff?.TotalLengthS, Set.LangTag, Set.Creator, Set.OwnerId);

        return Page();
    }

    /// <param name="on">The state the clicked heart offered. A post without one flips the favourite.</param>
    public async Task<IActionResult> OnPostFavouriteAsync(long id, string? returnUrl, bool? on)
    {
        if (CurrentUser is null)
            return signInFor(Url.IsLocalUrl(returnUrl) ? returnUrl : $"/beatmapsets/{id}");

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        string? status = await SetQueries.StatusAsync(conn, id);

        if (status is null or "removed" or "deleted")
            return NotFound();

        if (on is bool wanted)
            await Favourites.SetAsync(conn, CurrentUser.Id, id, wanted, HttpContext.RequestAborted);

        bool favourited = on ?? await Favourites.ToggleAsync(conn, CurrentUser.Id, id, HttpContext.RequestAborted);

        // A fetch()-driven toggle (the card grids) gets JSON back so the page never reloads or
        // jumps to the top; a plain form submit still redirects for no-JS fallback.
        if (string.Equals(Request.Headers["X-Requested-With"], "fetch", StringComparison.Ordinal))
        {
            int count = await SetQueries.FavouriteCountAsync(conn, id);
            return new JsonResult(new { favourited, count });
        }

        return Redirect(Url.IsLocalUrl(returnUrl) ? returnUrl : $"/beatmapsets/{id}");
    }

    /// <summary>
    /// Something sent after the session has ended: signing in comes back to the page it was sent from, where
    /// kept-text.js puts a text back in its box.
    /// </summary>
    private RedirectResult signInFor(string page) => Redirect("/login" + ReturnAddress.QueryFor(page));

    public async Task<IActionResult> OnPostReportAsync(long id, string? reason)
    {
        if (CurrentUser is null)
            return signInFor($"/beatmapsets/{id}");

        reason = reason?.Trim() ?? string.Empty;

        if (reason.Length == 0)
            return Redirect($"/beatmapsets/{id}");
        if (reason.Length > max_report_reason_length)
            reason = reason[..max_report_reason_length];

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        bool exists = await SetQueries.ReportableAsync(conn, id);

        if (!exists)
            return NotFound();

        await SetQueries.InsertReportAsync(conn, id, CurrentUser.Id, reason);

        // "true" not "1": the bool handler parameter binds via the default TypeConverter,
        // which rejects numeric strings.
        return Redirect($"/beatmapsets/{id}?reported=true");
    }

    // ---- description (owner or reviewer) ----

    /// <summary>
    /// Saves the set's plain-text description. Permission IS the UPDATE's WHERE clause
    /// (owner or map reviewer): an unpermitted or nonexistent target matches no row and answers
    /// NotFound, the page's convention (the custom cookie auth has no scheme for Forbid).
    /// Over-budget text is REJECTED, not truncated (the Settings bio rule: silently cutting
    /// someone's words is worse than making them shorten). updated_at is deliberately NOT
    /// bumped: the listing sorts on it, and a free re-newest lever on a text edit is the abuse
    /// vector the Discord feed already refuses to be (BuddyEndpoints).
    /// </summary>
    public async Task<IActionResult> OnPostDescriptionAsync(long id, string? description)
    {
        if (CurrentUser is null)
            return signInFor($"/beatmapsets/{id}");

        description = (description ?? string.Empty).ReplaceLineEndings("\n").Trim();

        if (description.Length > Settings.IndexModel.MaxDescriptionLength)
            return Redirect($"/beatmapsets/{id}?description=long");

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        if (!await SetQueries.UpdateDescriptionAsync(conn, id, description, CurrentUser.Id, CurrentUser.CanReviewMaps, HttpContext.RequestAborted))
            return NotFound();

        return Redirect($"/beatmapsets/{id}?saved=description");
    }

    // ---- collaborators (the owner, and the players concerned) ----

    /// <summary>Invites a player to a difficulty. A refusal is shown on the page, with nothing stored.</summary>
    public async Task<IActionResult> OnPostInviteAsync(long id, long beatmapId, string? username)
    {
        if (CurrentUser is null)
            return Redirect("/login");

        await using (var conn = await db.OpenAsync(HttpContext.RequestAborted))
        {
            if (await MapReviews.FindSetAsync(conn, id, null, forShare: false, HttpContext.RequestAborted) is not { } set
                || !Collaborators.MayInvite(config, set.OwnerId, set.Status, CurrentUser.Id))
                return NotFound();

            InviteError = await Collaborators.InviteAsync(conn, id, beatmapId, CurrentUser.Id, username ?? string.Empty, HttpContext.RequestAborted);
        }

        if (InviteError is null)
            return Redirect($"/beatmapsets/{id}#collaborators");

        InviteBeatmapId = beatmapId;
        InviteUsername = username;
        return await OnGetAsync(id);
    }

    public async Task<IActionResult> OnPostAcceptAsync(long id, long beatmapId)
    {
        if (CurrentUser is null)
            return Redirect("/login");

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        bool changed = await Collaborators.AcceptAsync(conn, id, beatmapId, CurrentUser.Id, HttpContext.RequestAborted);
        return await toCollaboratorsAsync(conn, id, CurrentUser.Id, changed);
    }

    /// <summary>Decline and Leave (the player), Cancel and Remove (the owner): <see cref="Collaborators.EndAsync"/> decides who may.</summary>
    public async Task<IActionResult> OnPostEndCollaboratorAsync(long id, long beatmapId, long userId)
    {
        if (CurrentUser is null)
            return Redirect("/login");

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        bool changed = await Collaborators.EndAsync(conn, id, beatmapId, userId, CurrentUser.Id, HttpContext.RequestAborted);
        return await toCollaboratorsAsync(conn, id, userId, changed);
    }

    /// <summary>Leads to the box also when nothing changed, as after a second click. The page decides who may see it.</summary>
    private async Task<IActionResult> toCollaboratorsAsync(NpgsqlConnection conn, long id, long userId, bool changed)
    {
        if (changed)
        {
            long ownerId = await conn.ExecuteScalarAsync<long>("SELECT owner_id FROM beatmapsets WHERE id=@id", new { id });
            await HttpContext.RequestServices.GetRequiredService<CacheEviction>().AfterSetChangedAsync(id, ownerId, userId);
        }

        return Redirect($"/beatmapsets/{id}#collaborators");
    }

    // ---- comments ----

    /// <summary>
    /// Posts one comment: any signed-in user (a restricted account can never reach here, the
    /// cookie middleware treats it as signed out), on a set that is visible and not removed
    /// (the favourite handler's status check). The insert and its owner notification share one
    /// transaction (<see cref="BeatmapsetComments.PostAsync"/>). No progressive enhancement:
    /// a comment post legitimately reloads the page.
    /// </summary>
    public async Task<IActionResult> OnPostCommentAsync(long id, string? body)
    {
        if (CurrentUser is null)
            return signInFor($"/beatmapsets/{id}#comments");

        // The page offers Settings instead of the comment box; this is for one opened before that.
        if (HttpContext.RequestServices.GetRequiredService<DiscordRequirement>().Blocks(CurrentUser))
            return Redirect("/settings");

        string normalized = BeatmapsetComments.Normalize(body);

        if (normalized.Length == 0)
            return Redirect($"/beatmapsets/{id}#comments");
        if (normalized.Length > BeatmapsetComments.MaxBodyLength)
            return Redirect($"/beatmapsets/{id}?comment=long#comments");

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        string? status = await SetQueries.StatusAsync(conn, id);

        if (status is null or "removed" or "deleted")
            return NotFound();

        // After the checks, so a 404 or an over-long refusal never burns comment budget.
        if (!BeatmapsetComments.PostLimiter.Allow(CurrentUser.Id.ToString(CultureInfo.InvariantCulture)))
            return Redirect($"/beatmapsets/{id}?comment=slow#comments");

        long commentId = await BeatmapsetComments.PostAsync(conn, id, CurrentUser.Id, normalized, HttpContext.RequestAborted);

        return Redirect(await BeatmapsetComments.UrlAsync(conn, id, commentId, CurrentUser.Id, HttpContext.RequestAborted));
    }

    /// <summary>
    /// Soft-deletes one comment. Permission is <see cref="BeatmapsetComments.SoftDeleteAsync"/>'s
    /// WHERE clause (author, set owner, or reviewer); no row means NotFound, whether the comment
    /// never existed, is already gone, or is simply not the caller's to remove
    /// (indistinguishable on purpose, the pin handlers' rule). A REVIEWER removing somebody
    /// else's comment on somebody else's set is moderation and writes the audit row in the same
    /// transaction as the removal; deleting your own comment, or tidying your own set's thread,
    /// is not.
    /// </summary>
    public async Task<IActionResult> OnPostDeleteCommentAsync(long id, long commentId)
    {
        if (CurrentUser is null)
            return Redirect("/login");

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);
        await using var tx = await conn.BeginTransactionAsync(HttpContext.RequestAborted);

        var deleted = await BeatmapsetComments.SoftDeleteAsync(
            conn, id, commentId, CurrentUser.Id, CurrentUser.CanReviewMaps, HttpContext.RequestAborted, tx);

        if (deleted is null)
            return NotFound();

        if (CommentModeration.IsModeration(deleted, CurrentUser.Id, CurrentUser.CanReviewMaps))
            await CommentModeration.RecordAsync(conn, CurrentUser.Id, id, commentId, tx);

        await tx.CommitAsync(HttpContext.RequestAborted);

        return Redirect($"/beatmapsets/{id}#comments");
    }

    // ---- deleting a map (its mapper) and restoring it (admin only) ----

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        if (CurrentUser is null)
            return Redirect("/login");

        return await deletion.DeleteAsync(CurrentUser, id, HttpContext.RequestAborted)
            ? Redirect($"/users/{CurrentUser.Id}")
            : NotFound();
    }

    public async Task<IActionResult> OnPostRestoreAsync(long id)
        => await deletion.RestoreAsync(CurrentUser, id, HttpContext.RequestAborted)
            ? Redirect($"/beatmapsets/{id}")
            : NotFound();

    // ---- reviewer controls (map_reviewer or admin only) ----

    public Task<IActionResult> OnPostRankAsync(long id, int? packageRevision) => reviewAsync(id, BeatmapsetReview.Rank, packageRevision);

    public Task<IActionResult> OnPostUnrankAsync(long id) => reviewAsync(id, BeatmapsetReview.Unrank);

    public Task<IActionResult> OnPostLoveAsync(long id, int? packageRevision) => reviewAsync(id, BeatmapsetReview.Love, packageRevision);

    public Task<IActionResult> OnPostUnloveAsync(long id) => reviewAsync(id, BeatmapsetReview.Unlove);

    /// <summary>For whoever may change it (<see cref="SongReview"/>): the song the map is of. Null for everyone else.</summary>
    public SongChoice? Song { get; private set; }

    public async Task<IActionResult> OnPostSongAsync(long id, string? pick)
        => await songs.PickAsync(CurrentUser, id, pick ?? "", HttpContext.RequestAborted)
            ? Redirect($"/beatmapsets/{id}?saved=song#song")
            : NotFound();

    /// <summary>
    /// The four levers, each a <see cref="BeatmapsetReview.Transition"/>; <see cref="BeatmapsetReview"/>
    /// owns who may pull them, the status change, its audit row and what a rank carries. 404 for
    /// non-reviewers, and for a reviewer acting on their OWN set (the site's custom cookie auth has
    /// no ASP.NET authentication scheme for Forbid()). Rank and Love post the version their page showed,
    /// <paramref name="seenVersion"/>.
    /// </summary>
    private async Task<IActionResult> reviewAsync(long id, BeatmapsetReview.Transition transition, int? seenVersion = null)
    {
        var outcome = await review.ApplyAsync(CurrentUser, id, transition, HttpContext.RequestAborted, seenVersion);

        if (outcome == BeatmapsetReview.Outcome.NotFound)
            return NotFound();

        // Refused as the metadata form refuses it: a plain redirect would show the same button again, and
        // the second press would rank the version nobody looked at.
        if (outcome == BeatmapsetReview.Outcome.NewerVersion)
            return new ContentResult { StatusCode = StatusCodes.Status409Conflict, Content = "please reload the page" };

        // A rank refused while the startup sweeps run: nothing changed, the reviewer presses again.
        if (outcome == BeatmapsetReview.Outcome.SweepsRunning)
        {
            Response.Headers.RetryAfter = StartupSweepGate.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return new ContentResult
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable,
                ContentType = "text/plain; charset=utf-8",
                Content = "Server is restarting, try again in a minute",
            };
        }

        // Wrong-state POSTs (double-submit, stale tab) are benign: land back on the page, which
        // shows the current state. A nonexistent set is a real 404, already answered above.
        return Redirect($"/beatmapsets/{id}");
    }

    // ---- display helpers ----

    /// <summary>
    /// What a link to a map is shown as, here and on /play: the song, the stats of the difficulty the page shows
    /// (backlog 418) and the picture, and the difficulty's name when the link <paramref name="named"/> it.
    /// </summary>
    public static (string Title, string Description, string? Image) PreviewOf(SetDetails set, DiffStats? diff, bool named)
    {
        string title = set.DisplayTitle(preferOriginal: false), artist = set.DisplayArtist(preferOriginal: false);

        return ($"{Seo.ShortArtist(artist)} - {title}" + (named && diff is not null ? $" [{diff.Name}]" : string.Empty),
            Seo.SetDescription(title, artist, set.Creator, diff?.Stars, diff?.TotalLengthS, diff?.TargetWpm),
            // On the canonical origin, like the canonical itself, rather than whatever host served
            // the request (backlog 417).
            set.CoverKey is null ? null : $"{Seo.CANONICAL_ORIGIN}/{set.CoverKey}/cover.jpg");
    }

    public static string FormatLength(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    /// <summary>The client's ScoreRank strings; X is the perfect rank, shown as SS like the game.
    /// Delegates to <see cref="GradeDisplay"/>, the one mapping every grade surface reads.</summary>
    public static string GradeLabel(string rank) => GradeDisplay.Label(rank);

    public static string GradeClass(string rank) => GradeDisplay.CssClass(rank);

    public sealed record SetDetails(
        long Id, string Title, string Artist, string? TitleUnicode, string? ArtistUnicode, string Source, string Tags, string Description,
        string Status, bool Explicit, string Creator, bool OwnerRestricted, long OwnerId, string? CoverKey, string? PreviewUrl,
        int PlayCount, int FavouriteCount, int DownloadCount,
        DateTime SubmittedAt, DateTime UpdatedAt, bool IsFavourited, bool HasPackage, string Language,
        bool HasPlayableDiff, string Languages)
    {
        /// <summary>
        /// Whether the browser can play this set (backlog 418). Must stay equal to
        /// <see cref="BeatmapsetCardModel.CanWebplay"/> and the /play picker's
        /// <c>playable_filter</c> (<see cref="Play.IndexModel"/>), or the set page would promise a
        /// browser play the picker cannot load.
        /// </summary>
        public bool CanWebplay => Endpoints.BeatmapsetEndpoints.IsPublished(Status) && HasPackage && HasPlayableDiff;

        public string StatusLabel => BeatmapsetDisplay.StatusLabel(Status);
        public string PillClass => BeatmapsetDisplay.PillClass(Status);
        public string? CoverUrl => CoverKey is null ? null : $"/{CoverKey}/cover.jpg";
        public IEnumerable<string> TagList =>
            Tags.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct();

        /// <summary>Display casing of the stored language, or null when the set has none yet
        /// (019_language.sql), in which case the page renders no language chip at all.</summary>
        public string? LanguageDisplay => BeatmapLanguages.DisplayName(Language);

        /// <summary>
        /// Every language of the set (backlog 472) with its display casing, in the mapper's order, for one
        /// chip each; empty when the set has none yet. Falls back to the single <see cref="Language"/> for a
        /// row whose list is empty while its language is not, which no writer leaves behind (both move
        /// together, 057_languages.sql) but costs nothing to tolerate.
        /// </summary>
        public IReadOnlyList<(string Name, string Display)> LanguageChips
            => (BeatmapLanguages.FromStoredList(Languages) is { Length: > 0 } list ? list : Language.Length > 0 ? [Language] : [])
               .Select(l => (Name: l, Display: BeatmapLanguages.DisplayName(l)))
               .Where(l => l.Display != null)
               .Select(l => (l.Name, l.Display!))
               .ToArray();

        /// <summary>Title, or its original non-romanized text when the viewer prefers that.</summary>
        public string DisplayTitle(bool preferOriginal) => MetadataDisplay.Pick(Title, TitleUnicode, preferOriginal);

        /// <summary>Artist, or its original non-romanized text when the viewer prefers that.</summary>
        public string DisplayArtist(bool preferOriginal) => MetadataDisplay.Pick(Artist, ArtistUnicode, preferOriginal);

        /// <summary>The BCP 47 tag of the song's language, or null (see <see cref="BeatmapLanguages.LangTag"/>).</summary>
        public string? LangTag => BeatmapLanguages.LangTag(Language);

        /// <summary>
        /// The tag for the ROMANISED lyrics: the language in Latin script (<c>ja-Latn</c>,
        /// <c>ru-Latn</c>) for a language that is not written in it, so a screen reader keeps its
        /// Japanese or Russian voice and still reads the romaji as the transliteration it is, and
        /// the bare tag for one that already is (<c>en</c>, <c>fr</c>).
        /// </summary>
        public string? RomanisedLangTag => BeatmapLanguages.RomanisedLangTag(Language);
    }

    /// <summary>One difficulty's stats. <see cref="Lyrics"/> is the stored per-difficulty lyric
    /// text (one lyric line per '\n', author's casing; ParsedDifficulty.LyricsText), empty when
    /// unknown (blank map, or the v8 backfill has not reached the row), which hides the lyrics
    /// section. <see cref="WpmCurve"/> and the two peaks come from 028_wpm_curve.sql and are null
    /// together, on the same terms: either the v11 backfill has not reached this row yet, or the
    /// map is too short for LyricWpmCurve to measure. Both mean "no graph", so the page tests
    /// <see cref="HasPaceCurve"/> and shows a note instead.</summary>
    /// <remarks>
    /// PROPERTIES, not a positional record like <see cref="SetDetails"/> above, and the array is
    /// why: Dapper matches a positional record's constructor by comparing each parameter's type
    /// against the reader's, and Npgsql reports an array column's type as the bare
    /// <see cref="Array"/> rather than <c>float[]</c>, so no constructor ever matches and the query
    /// throws. Its property path is the tolerant one. The upside is that this record binds BY NAME,
    /// so a new column can be added anywhere in the SELECT.
    /// </remarks>
    public sealed record DiffStats
    {
        public long Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public double TotalLengthS { get; init; }
        public int? WordCount { get; init; }
        public int? CharCount { get; init; }
        public double? Wpm { get; init; }
        public double Stars { get; init; }
        public string Lyrics { get; init => field = Typeability.ToPlain(value); } = string.Empty; // the column holds stand-ins
        public double? PeakWpm { get; init; }
        public double? PeakCpm { get; init; }

        /// <summary>
        /// The peak as it is shown: never below the average, as in the game (its ApplyPeakFloor). The peak is
        /// measured over a longer stretch than a very short map has, so the stored one can be lower.
        /// </summary>
        public double? ShownPeakWpm => PeakWpm is double peak && Wpm is double average ? Math.Max(peak, average) : PeakWpm;

        /// <summary>
        /// The pace to sustain: the average WPM across the fastest fifth of the map's lyric lines of
        /// at least three words (033_target_wpm.sql, LyricPace v18, the eligibility floor added in
        /// v20). NULL until the v18 sweep reaches the row, so the
        /// page drops it rather than printing a fabricated 0, exactly as it does for the peaks.
        /// </summary>
        public double? TargetWpm { get; init; }

        public float[]? WpmCurve { get; init; }

        /// <summary>
        /// The mapper-chosen lyric font family (037_lyric_font.sql, backlog 291), or null when the
        /// difficulty names none, which hides the stats row entirely. Display only: the desktop
        /// client is what renders the font; the browser player deliberately does not (its layout
        /// runs on JetBrains Mono's fixed advance).
        /// </summary>
        public string? LyricFont { get; init; }

        /// <summary>
        /// The lyrics in their ORIGINAL SCRIPT (039_lyrics_original.sql, backlog 332), aligned line
        /// for line with <see cref="Lyrics"/>, or empty when the difficulty carries none. A
        /// difficulty with originals is one the desktop client's Polyglot mod can play (ranked since
        /// PR 43, local only on a Chinese or Korean map).
        /// </summary>
        public string LyricsOriginal { get; init => field = Typeability.ToPlain(value); } = string.Empty;

        /// <summary>Whether this difficulty carries originals, so Polyglot is available on it.</summary>
        public bool HasOriginals => LyricsOriginal.Length > 0;

        /// <summary>
        /// The lyric lines paired with their originals, one entry per stored line of
        /// <see cref="Lyrics"/>; <c>Original</c> is null on a line that has none. Built from the
        /// two aligned columns, so a stale or hand-edited original column that has more lines than
        /// the lyrics is cut to the lyrics, and one with fewer leaves the tail without originals,
        /// rather than shifting a line onto the wrong translation.
        /// </summary>
        public IReadOnlyList<(string Romanised, string? Original)> LyricLines
        {
            get
            {
                string[] romanised = Lyrics.Split('\n');
                string[] originals = HasOriginals ? LyricsOriginal.Split('\n') : [];

                return romanised
                    .Select((line, i) => (line, i < originals.Length && originals[i].Trim().Length > 0 ? originals[i] : null))
                    .ToList();
            }
        }

        /// <summary>A non-zero bar is never invisible, however small it is next to the peak
        /// (<c>BarChartModel</c>'s min_visible_height, in the percentage units used here).</summary>
        private const double min_visible_percent = 3;

        private IReadOnlyList<PaceBar>? paceBars;

        /// <summary>True when there is something to plot: at least one bar above zero.</summary>
        public bool HasPaceCurve => WpmCurve is { Length: > 0 } curve && curve.Any(v => v > 0);

        /// <summary>
        /// Typeable cells per word over the whole difficulty, the same quantity as
        /// <c>LyricPace.PaceStatistics.AverageCharsPerWord</c> and computed the same way, from the
        /// two counts already on the row: NO COLUMN OF ITS OWN, because there is nothing here that
        /// <c>char_count</c> and <c>word_count</c> do not already say.
        ///
        /// <para>It sits beside Average WPM on the page because it is what turns that number into
        /// something a reader can interpret: WPM is CPM/5 flat since LyricPace v15, so this says how
        /// far the map's own words are from the 5 the unit assumes. Null (row omitted) when either
        /// count is missing or the map has no words, so the page never prints a NaN or a fabricated
        /// 0, exactly as the Words and Characters rows above it already behave.</para>
        /// </summary>
        public double? AverageCharsPerWord =>
            WordCount is int words and > 0 && CharCount is int chars ? (double)chars / words : null;

        /// <summary>
        /// The stored curve laid out for the graph: one bar per point, each a percentage of the
        /// plot's height, tallest bar at 100. Computed here rather than in the .cshtml because
        /// Razor is a poor place for arithmetic (no test can reach it, and every expression has to
        /// fight the request's culture), the same split <c>BarChartModel</c> makes.
        /// </summary>
        public IReadOnlyList<PaceBar> PaceBars => paceBars ??= layOutPace();

        private IReadOnlyList<PaceBar> layOutPace()
        {
            if (WpmCurve is not { Length: > 0 } curve)
                return [];

            float peak = curve.Max();

            if (peak <= 0)
                return [];

            // Ties go to the FIRST occurrence, as in BarChartModel: with one bar to highlight, the
            // earlier moment is the one a reader is less likely to infer from context.
            int peakIndex = Array.IndexOf(curve, peak);

            var bars = new List<PaceBar>(curve.Length);

            for (int i = 0; i < curve.Length; i++)
            {
                double value = curve[i];

                bars.Add(new PaceBar(
                    HeightPercent: value <= 0 ? 0 : Math.Max(min_visible_percent, value / peak * 100),
                    IsPeak: i == peakIndex,
                    Label: value <= 0
                        ? "no window here"
                        : value.ToString("0", CultureInfo.InvariantCulture) + " WPM"));
            }

            return bars;
        }
    }

    /// <summary>One bar of the WPM graph, in percent of the plot height (0 for an empty bucket).</summary>
    public sealed record PaceBar(double HeightPercent, bool IsPeak, string Label)
    {
        /// <summary>A bucket no rolling window starts in. Drawn as a baseline stub by CSS, so it
        /// carries no inline height at all and can never be misread as a small value.</summary>
        public bool IsEmpty => HeightPercent <= 0;

        /// <summary>Invariant CSS length, never the request's culture ("12,5%" is not a length).</summary>
        public string HeightCss => HeightPercent.ToString("0.##", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>
    /// One leaderboard row. Judgement counts come from the statistics jsonb (wire keys
    /// great/ok/meh/miss), and the engine's own tier names are the same words, so the labels are
    /// the keys (see the fork's TypeBeatJudgements.cs).
    /// </summary>
    public sealed record ScoreRow(
        long ScoreId, long UserId, string Username, string? AvatarKey, long TotalScore, double Accuracy,
        int MaxCombo, string Rank, DateTime EndedAt, string ModsJson, string StatisticsJson, bool HasReplay, string CountryCode)
    {
        /// <summary>Uploaded avatar, or null → the initial-letter fallback.</summary>
        public string? AvatarUrl => AvatarKey is null ? null : $"/{AvatarKey}";

        private JObject? statistics;
        private JObject Statistics => statistics ??= JObject.Parse(string.IsNullOrEmpty(StatisticsJson) ? "{}" : StatisticsJson);

        /// <summary>
        /// The top quality tier. It counts <c>perfect</c> as well as <c>great</c>, and that is the
        /// one place on this page that has to know backlog 133's four-tier ladder SHIPPED: a row
        /// stored in that window carries a <c>perfect</c> key nothing else here reads, so leaving it
        /// out would print a row whose tier counts do not add up to the map. Only such a row can
        /// have one, so for every play judged under today's three tiers this is exactly
        /// <c>great</c>.
        /// </summary>
        public int Great => (Statistics.Value<int?>("perfect") ?? 0) + (Statistics.Value<int?>("great") ?? 0);

        public int Ok => Statistics.Value<int?>("ok") ?? 0;
        public int Meh => Statistics.Value<int?>("meh") ?? 0;

        /// <summary>
        /// Characters the play did not type right, or null for a play with none: cells the song
        /// scrolled past untyped PLUS cells left holding a wrong character (the <c>good</c> key),
        /// folded together by <see cref="JudgementDisplay.MissColumn"/> since backlog 213. Nullable,
        /// unlike the quality tiers above, so that it renders BLANK at zero the way
        /// <see cref="Typos"/> beside it always has (backlog 140): a clean run showing "0 misses"
        /// next to an empty typo cell read as two different kinds of nothing.
        ///
        /// <para>With the fold, <see cref="Great"/> + <see cref="Ok"/> + <see cref="Meh"/> + this
        /// column sum to the map's judged cell count, which they had not done since backlog 124 gave
        /// the uncorrected typo a key nothing displayed.</para>
        /// </summary>
        public int? Miss => JudgementDisplay.MissColumn(Statistics);

        /// <summary>
        /// TYPOS: wrong KEYPRESSES, one per press, carried on the wire under the <c>combo_break</c>
        /// key (backlog 72, renamed to the player's vocabulary by 140), or null when this play does
        /// not CARRY the stat. Absence is not zero: every score submitted before the key existed
        /// simply has none, and a clean play has none either (client and browser both omit
        /// zero-valued entries), so the column appears only once some row on this board has one and
        /// an old play never renders a fabricated clean run.
        ///
        /// <para>This is the ONE typo number the site shows (backlog 140). The other one used to sit
        /// beside it: the count of cells left holding a wrong character at the seal, the <c>good</c>
        /// key. Every such cell implied a wrong keypress, so this event count already covers it, and
        /// the seal-state count stopped being a surfaced statistic on both sides at once. Since
        /// backlog 213 that cell count is not invisible either: it is in <see cref="Miss"/>, where
        /// the character the player never typed right belongs.</para>
        ///
        /// <para>NOT ITSELF FOLDED, and a different statement from the one beside it: this counts
        /// wrong KEYPRESSES as events, the corrected ones included, where <see cref="Miss"/> counts
        /// CELLS. pp does subtract the uncorrected ones from its typo term so that one flub is
        /// priced by exactly one term (<see cref="PerformancePoints.CountNotes"/>), but that is
        /// pricing and this is accounting: a player who mistyped nine characters and fixed five made
        /// nine mistakes.</para>
        /// </summary>
        public int? Typos => Statistics.Value<int?>("combo_break");

        /// <summary>
        /// Mod badges from the mods jsonb ([{acronym, settings}] wire shape), each carrying the
        /// track rate when it is a rate mod (see <see cref="ScoreMods.Parse"/>).
        /// </summary>
        public IReadOnlyList<ScoreMod> Mods => mods ??= ScoreMods.Parse(ModsJson);

        private IReadOnlyList<ScoreMod>? mods;
    }
}
