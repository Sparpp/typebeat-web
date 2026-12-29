using Newtonsoft.Json;

namespace Typebeat.Web.Wire;

/// <summary>
/// A set's map reviews as the editor reads them (<c>GET /api/v2/beatmapsets/{id}/reviews</c>), into the game's
/// <c>APIMapReviewList</c>: who owns the set, whether it can be reviewed now, the round, the live difficulties with
/// the checksum a local copy must match, and the reviews (Endpoints/MapReviewEndpoints.cs).
/// </summary>
public sealed class MapReviewListWire
{
    [JsonProperty("set_id")]
    public long SetId { get; init; }

    [JsonProperty("owner_id")]
    public long OwnerId { get; init; }

    [JsonProperty("reviewable")]
    public bool Reviewable { get; init; }

    /// <summary>Whether the caller may delete anyone's review on this set.</summary>
    [JsonProperty("can_moderate")]
    public bool CanModerate { get; init; }

    /// <summary>The round version, 0 when the set has none.</summary>
    [JsonProperty("version_no")]
    public int VersionNo { get; init; }

    [JsonProperty("beatmaps")]
    public List<MapReviewBeatmapWire> Beatmaps { get; init; } = [];

    [JsonProperty("reviews")]
    public List<MapReviewWire> Reviews { get; init; } = [];

    /// <summary>
    /// Every stored version's top-level .osu SHA-256s, newest version first (backlog 557,
    /// <see cref="Social.MapReviews.OsuHistoryAsync"/>). Always sent, empty when there is nothing to list: the game reads an
    /// ABSENT field as a server without the review copy routes.
    /// </summary>
    [JsonProperty("osu_history")]
    public List<MapReviewOsuVersionWire> OsuHistory { get; init; } = [];
}

/// <summary>
/// One top-level .osu file one stored version of a set carried, read into the game's <c>APIMapReviewOsuVersion</c>. The game
/// matches it against the SHA-256 of its own .osu files, so a local difficulty that is an older upload left unedited is
/// told apart from one that was edited, with no file read here.
/// </summary>
public sealed class MapReviewOsuVersionWire
{
    /// <summary>The version that carried the file; any version, an admin stem cut included.</summary>
    [JsonProperty("version_no")]
    public int VersionNo { get; init; }

    /// <summary>The SHA-256 of the file's bytes, lowercase hex.</summary>
    [JsonProperty("sha256")]
    public string Sha256 { get; init; } = string.Empty;
}

/// <summary>
/// What the game builds a review copy from (<c>GET /api/v2/beatmapsets/{id}/reviews/copy</c>, backlog 557), read into its
/// <c>APIMapReviewCopy</c>: the latest stored version's file list, which is what the download serves, and every .osu of it
/// inline, so the game fetches only the other files it does not already have (Endpoints/MapReviewEndpoints.cs).
/// </summary>
public sealed class MapReviewCopyWire
{
    /// <summary>
    /// The set's round, the listing's <c>version_no</c>: the files are the latest version's, which is that round's upload
    /// plus whatever collaborators uploaded and an admin stem cut added since.
    /// </summary>
    [JsonProperty("version_no")]
    public int VersionNo { get; init; }

    /// <summary>Every file of the version, video included, ordered by name.</summary>
    [JsonProperty("files")]
    public List<MapReviewCopyFileWire> Files { get; init; } = [];

    /// <summary>Every .osu of <see cref="Files"/> with its bytes, one per distinct SHA-256, in or out of a folder.</summary>
    [JsonProperty("charts")]
    public List<MapReviewCopyChartWire> Charts { get; init; } = [];
}

/// <summary>One file of a review copy's version, read into the game's <c>APIMapReviewCopyFile</c>.</summary>
public sealed class MapReviewCopyFileWire
{
    /// <summary>The path inside the set as stored, folders separated by '/'.</summary>
    [JsonProperty("filename")]
    public string Filename { get; init; } = string.Empty;

    /// <summary>The SHA-256 of the file, lowercase hex: what <c>.../reviews/copy/files/{sha256}</c> serves it by.</summary>
    [JsonProperty("sha256")]
    public string Sha256 { get; init; } = string.Empty;

    [JsonProperty("size")]
    public long Size { get; init; }
}

/// <summary>One .osu of a review copy with its exact bytes, read into the game's <c>APIMapReviewCopyChart</c>.</summary>
public sealed class MapReviewCopyChartWire
{
    [JsonProperty("sha256")]
    public string Sha256 { get; init; } = string.Empty;

    /// <summary>
    /// The stored bytes, untouched (Newtonsoft writes a byte array as standard padded base64), so their md5 is the
    /// difficulty's <c>beatmaps.checksum_md5</c>.
    /// </summary>
    [JsonProperty("content")]
    public byte[] Content { get; init; } = [];
}

/// <summary>One live difficulty of the set, read into the game's <c>APIMapReviewBeatmap</c>.</summary>
public sealed class MapReviewBeatmapWire
{
    [JsonProperty("id")]
    public long Id { get; init; }

    /// <summary>The difficulty name.</summary>
    [JsonProperty("version")]
    public string Version { get; init; } = string.Empty;

    /// <summary>The md5 of the difficulty file, lowercase hex.</summary>
    [JsonProperty("checksum")]
    public string Checksum { get; init; } = string.Empty;

    /// <summary>The players who accepted this difficulty from the owner; left out when there are none.</summary>
    [JsonProperty("collaborators", NullValueHandling = NullValueHandling.Ignore)]
    public long[]? Collaborators { get; init; }
}

/// <summary>One player's review of one round of a set, read into the game's <c>APIMapReview</c>.</summary>
public sealed class MapReviewWire
{
    [JsonProperty("id")]
    public long Id { get; init; }

    [JsonProperty("version_no")]
    public int VersionNo { get; init; }

    /// <summary>Whether <see cref="VersionNo"/> is still the set's round.</summary>
    [JsonProperty("current")]
    public bool Current { get; init; }

    [JsonProperty("user_id")]
    public long UserId { get; init; }

    [JsonProperty("user")]
    public ScoreUserWire? User { get; init; }

    [JsonProperty("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonProperty("updated_at")]
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Whether the set's owner hid it from their tray; only ever true in the owner's own answers.</summary>
    [JsonProperty("hidden")]
    public bool Hidden { get; init; }

    /// <summary>The live flags; withdrawn ones are never sent.</summary>
    [JsonProperty("flags")]
    public List<MapReviewFlagWire> Flags { get; init; } = [];
}

/// <summary>One live flag, read into the game's <c>APIMapReviewFlag</c>. Enumerations travel as strings.</summary>
public sealed class MapReviewFlagWire
{
    [JsonProperty("id")]
    public long Id { get; init; }

    [JsonProperty("beatmap_id")]
    public long? BeatmapId { get; init; }

    [JsonProperty("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonProperty("severity")]
    public string Severity { get; init; } = string.Empty;

    [JsonProperty("scope")]
    public string Scope { get; init; } = string.Empty;

    [JsonProperty("line_index")]
    public int? LineIndex { get; init; }

    [JsonProperty("line_count")]
    public int? LineCount { get; init; }

    [JsonProperty("unit_index")]
    public int? UnitIndex { get; init; }

    [JsonProperty("part")]
    public string? Part { get; init; }

    [JsonProperty("boundary_index")]
    public int? BoundaryIndex { get; init; }

    [JsonProperty("line_text")]
    public string? LineText { get; init; }

    [JsonProperty("word_text")]
    public string? WordText { get; init; }

    [JsonProperty("anchor_ms")]
    public double? AnchorMs { get; init; }

    [JsonProperty("word_start_ms")]
    public double? WordStartMs { get; init; }

    [JsonProperty("word_end_ms")]
    public double? WordEndMs { get; init; }

    [JsonProperty("target_ms")]
    public double? TargetMs { get; init; }

    [JsonProperty("target_count")]
    public int? TargetCount { get; init; }

    [JsonProperty("target_split")]
    public string? TargetSplit { get; init; }

    [JsonProperty("text")]
    public string? Text { get; init; }

    [JsonProperty("status")]
    public string Status { get; init; } = string.Empty;

    [JsonProperty("resolution_note")]
    public string? ResolutionNote { get; init; }

    [JsonProperty("resolved_at")]
    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>1 for the review's first submission, then 2, 3 for flags added later.</summary>
    [JsonProperty("batch")]
    public int Batch { get; init; }

    [JsonProperty("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Setting scope: the editor screen the field is on, <c>setup</c> or <c>timing</c>.</summary>
    [JsonProperty("setting_screen")]
    public string? SettingScreen { get; init; }

    /// <summary>Setting scope: the field's stable key on that screen, opaque to the server.</summary>
    [JsonProperty("setting_key")]
    public string? SettingKey { get; init; }

    /// <summary>Setting scope: what the field is called, for display.</summary>
    [JsonProperty("setting_label")]
    public string? SettingLabel { get; init; }

    /// <summary>
    /// A collaborator's upload changed the chart since the flag. Only in the current round; left out when false.
    /// </summary>
    [JsonProperty("outdated", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool Outdated { get; init; }
}

/// <summary>
/// The review activity on the caller's own sets (<c>GET /api/v2/me/map-review-activity?since=</c>), read into the
/// game's <c>APIMapReviewActivity</c>, which notifies the owner from it (backlog 556), and, when the request opts in
/// with <c>answers=1</c>, the owners' answers to the caller's own reviews, which notify the reviewer (backlog 572),
/// and with <c>uploads=1</c> the new versions others uploaded of the maps the caller owns or collaborates on, and with
/// <c>invites=1</c> the caller's open invites.
/// See <see cref="Social.MapReviews.ActivityAsync"/> for what counts.
/// </summary>
public sealed class MapReviewActivityWire
{
    /// <summary>
    /// What to send as <c>since</c> next time: an ISO-8601 UTC time to the microsecond. Opaque to the game, which keeps
    /// it and sends it back unchanged.
    /// </summary>
    [JsonProperty("cursor")]
    public string Cursor { get; init; } = string.Empty;

    /// <summary>Whether more activity follows the cursor already, so the game should ask again straight away.</summary>
    [JsonProperty("more")]
    public bool More { get; init; }

    /// <summary>
    /// Oldest first: a <see cref="MapReviewActivityItemWire"/> per review and, each only when the request opted in, a
    /// <see cref="MapReviewAnswerItemWire"/> per review, a <see cref="MapUploadItemWire"/> per map and uploader and a
    /// <see cref="MapInviteItemWire"/> per invite. Each is written as its own type, so without an opt-in nothing changed.
    /// </summary>
    [JsonProperty("items")]
    public List<object> Items { get; init; } = [];
}

/// <summary>One review's activity, read into the game's <c>APIMapReviewActivityItem</c>.</summary>
public sealed class MapReviewActivityItemWire
{
    /// <summary><c>review</c> (started after the cursor) or <c>flags</c> (flags added to an earlier review).</summary>
    [JsonProperty("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonProperty("set_id")]
    public long SetId { get; init; }

    [JsonProperty("artist")]
    public string Artist { get; init; } = string.Empty;

    [JsonProperty("title")]
    public string Title { get; init; } = string.Empty;

    [JsonProperty("review_id")]
    public long ReviewId { get; init; }

    [JsonProperty("reviewer_id")]
    public long ReviewerId { get; init; }

    [JsonProperty("reviewer_username")]
    public string ReviewerUsername { get; init; } = string.Empty;

    /// <summary>The live flags it brought: all of a new review's, or the ones just added.</summary>
    [JsonProperty("flags")]
    public int Flags { get; init; }

    /// <summary>When its latest flags were placed.</summary>
    [JsonProperty("at")]
    public DateTimeOffset At { get; init; }
}

/// <summary>
/// The set owner's answers to one of the caller's own reviews (backlog 572), read into the game's
/// <c>APIMapReviewActivityItem</c> with kind <c>answers</c>. Sent only to a request that opts in with
/// <c>answers=1</c>: a game from before it reads every item as a review or flags item, so it must never get one.
/// </summary>
public sealed class MapReviewAnswerItemWire
{
    /// <summary>Always <c>answers</c>.</summary>
    [JsonProperty("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonProperty("set_id")]
    public long SetId { get; init; }

    [JsonProperty("artist")]
    public string Artist { get; init; } = string.Empty;

    [JsonProperty("title")]
    public string Title { get; init; } = string.Empty;

    [JsonProperty("review_id")]
    public long ReviewId { get; init; }

    /// <summary>The set's owner, who gave the answers.</summary>
    [JsonProperty("owner_id")]
    public long OwnerId { get; init; }

    [JsonProperty("owner_username")]
    public string OwnerUsername { get; init; } = string.Empty;

    /// <summary>Flags whose answer changed to fixed.</summary>
    [JsonProperty("fixed")]
    public int Fixed { get; init; }

    /// <summary>Flags whose answer changed to won't fix, or whose won't fix reason changed.</summary>
    [JsonProperty("wont_fix")]
    public int WontFix { get; init; }

    /// <summary>Flags whose answer was taken back, leaving them open again.</summary>
    [JsonProperty("reopened")]
    public int Reopened { get; init; }

    /// <summary>When the latest of these answers was given.</summary>
    [JsonProperty("at")]
    public DateTimeOffset At { get; init; }
}

/// <summary>
/// Versions somebody else uploaded of a map the caller owns or collaborates on, the game's
/// <c>APIMapReviewActivityItem</c> with kind <c>upload</c>. Only for a request with <c>uploads=1</c>.
/// </summary>
public sealed class MapUploadItemWire
{
    /// <summary>Always <c>upload</c>.</summary>
    [JsonProperty("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonProperty("set_id")]
    public long SetId { get; init; }

    [JsonProperty("artist")]
    public string Artist { get; init; } = string.Empty;

    [JsonProperty("title")]
    public string Title { get; init; } = string.Empty;

    [JsonProperty("uploader_id")]
    public long UploaderId { get; init; }

    [JsonProperty("uploader_username")]
    public string UploaderUsername { get; init; } = string.Empty;

    /// <summary>When that version went live.</summary>
    [JsonProperty("at")]
    public DateTimeOffset At { get; init; }
}

/// <summary>
/// An open invite of the caller's to a difficulty of somebody else's map, the game's <c>APIMapReviewActivityItem</c>
/// with kind <c>invite</c>. Only for a request with <c>invites=1</c>.
/// </summary>
public sealed class MapInviteItemWire
{
    /// <summary>Always <c>invite</c>.</summary>
    [JsonProperty("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonProperty("set_id")]
    public long SetId { get; init; }

    [JsonProperty("artist")]
    public string Artist { get; init; } = string.Empty;

    [JsonProperty("title")]
    public string Title { get; init; } = string.Empty;

    [JsonProperty("beatmap_id")]
    public long BeatmapId { get; init; }

    [JsonProperty("difficulty")]
    public string Difficulty { get; init; } = string.Empty;

    /// <summary>The set's owner, who invited them.</summary>
    [JsonProperty("owner_id")]
    public long OwnerId { get; init; }

    [JsonProperty("owner_username")]
    public string OwnerUsername { get; init; } = string.Empty;

    /// <summary>When they were invited.</summary>
    [JsonProperty("at")]
    public DateTimeOffset At { get; init; }
}

/// <summary>
/// Who works on a set (<c>GET /api/v2/beatmapsets/{setId}/collaborators</c>), read into the game's
/// <c>APIMapCollaborators</c>: everyone for the owner, only their own rows for anybody else.
/// </summary>
public sealed class MapCollaboratorsWire
{
    [JsonProperty("can_invite")]
    public bool CanInvite { get; init; }

    [JsonProperty("collaborators")]
    public List<MapCollaboratorWire> Collaborators { get; init; } = [];
}

/// <summary>One player on one difficulty.</summary>
public sealed class MapCollaboratorWire
{
    [JsonProperty("beatmap_id")]
    public long BeatmapId { get; init; }

    [JsonProperty("difficulty")]
    public string Difficulty { get; init; } = string.Empty;

    [JsonProperty("user_id")]
    public long UserId { get; init; }

    [JsonProperty("username")]
    public string Username { get; init; } = string.Empty;

    /// <summary>False while it is an open invite.</summary>
    [JsonProperty("accepted")]
    public bool Accepted { get; init; }

    /// <summary>Whether the difficulty is on the map just now; an invite to one that is not cannot be accepted.</summary>
    [JsonProperty("on_map")]
    public bool OnMap { get; init; }
}

/// <summary>The answer to deleting a review: <c>{"deleted": true}</c>.</summary>
public sealed class MapReviewDeletedWire
{
    [JsonProperty("deleted")]
    public bool Deleted { get; init; } = true;
}

/// <summary>
/// The body of <c>POST /api/v2/beatmapsets/{id}/reviews</c> as the game's <c>SubmitMapReviewRequest</c> builds it:
/// <c>{"version_no": n, "flags": [...]}</c>.
/// </summary>
public sealed class MapReviewSubmitBody
{
    [JsonProperty("version_no")]
    public int? VersionNo { get; set; }

    [JsonProperty("flags")]
    public List<MapReviewFlagInput?>? Flags { get; set; }
}

/// <summary>
/// One submitted flag: the Flag fields from <c>beatmap_id</c> through <c>text</c>, plus <c>beatmap_md5</c> and the
/// three setting fields.
/// A field the flag's scope does not use is absent (null). <see cref="Social.MapReviews.Refusal"/> is the
/// predicate over it.
/// </summary>
public sealed class MapReviewFlagInput
{
    [JsonProperty("beatmap_id")]
    public long? BeatmapId { get; set; }

    [JsonProperty("kind")]
    public string? Kind { get; set; }

    [JsonProperty("severity")]
    public string? Severity { get; set; }

    [JsonProperty("scope")]
    public string? Scope { get; set; }

    [JsonProperty("line_index")]
    public int? LineIndex { get; set; }

    [JsonProperty("line_count")]
    public int? LineCount { get; set; }

    [JsonProperty("unit_index")]
    public int? UnitIndex { get; set; }

    [JsonProperty("part")]
    public string? Part { get; set; }

    [JsonProperty("boundary_index")]
    public int? BoundaryIndex { get; set; }

    [JsonProperty("line_text")]
    public string? LineText { get; set; }

    [JsonProperty("word_text")]
    public string? WordText { get; set; }

    [JsonProperty("anchor_ms")]
    public double? AnchorMs { get; set; }

    [JsonProperty("word_start_ms")]
    public double? WordStartMs { get; set; }

    [JsonProperty("word_end_ms")]
    public double? WordEndMs { get; set; }

    [JsonProperty("target_ms")]
    public double? TargetMs { get; set; }

    [JsonProperty("target_count")]
    public int? TargetCount { get; set; }

    [JsonProperty("target_split")]
    public string? TargetSplit { get; set; }

    [JsonProperty("text")]
    public string? Text { get; set; }

    /// <summary>The checksum of the difficulty the flag was placed on; required unless the scope is <c>set</c> or <c>setting</c>.</summary>
    [JsonProperty("beatmap_md5")]
    public string? BeatmapMd5 { get; set; }

    /// <summary>Setting scope only: <c>setup</c> or <c>timing</c>.</summary>
    [JsonProperty("setting_screen")]
    public string? SettingScreen { get; set; }

    /// <summary>Setting scope only: the field's stable key on that screen, 1 to 200 characters.</summary>
    [JsonProperty("setting_key")]
    public string? SettingKey { get; set; }

    /// <summary>Setting scope only: what the field is called, 1 to 200 characters.</summary>
    [JsonProperty("setting_label")]
    public string? SettingLabel { get; set; }
}

/// <summary>The body of the resolve route: <c>{"status": s, "note": t}</c>.</summary>
public sealed class MapReviewResolveBody
{
    [JsonProperty("status")]
    public string? Status { get; set; }

    [JsonProperty("note")]
    public string? Note { get; set; }
}

/// <summary>
/// The body of the edit route (backlog 584), as the game's <c>EditMapReviewFlagRequest</c> builds it: what the reviewer
/// chooses for a sent flag, its kind, severity and the kind's one detail, with the same names and meaning as in
/// <see cref="MapReviewFlagInput"/>. The flag's place, snapshot and difficulty are not part of it: they never change.
/// </summary>
public sealed class MapReviewEditBody
{
    [JsonProperty("kind")]
    public string? Kind { get; set; }

    [JsonProperty("severity")]
    public string? Severity { get; set; }

    [JsonProperty("target_ms")]
    public double? TargetMs { get; set; }

    [JsonProperty("target_count")]
    public int? TargetCount { get; set; }

    [JsonProperty("target_split")]
    public string? TargetSplit { get; set; }

    [JsonProperty("text")]
    public string? Text { get; set; }
}

/// <summary>The body of the hide route: <c>{"hidden": bool}</c>.</summary>
public sealed class MapReviewHideBody
{
    [JsonProperty("hidden")]
    public bool? Hidden { get; set; }
}
