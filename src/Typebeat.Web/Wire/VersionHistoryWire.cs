using Newtonsoft.Json;

namespace Typebeat.Web.Wire;

/// <summary><c>GET /api/v2/beatmapsets/{setId}/versions</c>: a set's stored versions, newest first.</summary>
public sealed class SetVersionListWire
{
    [JsonProperty("versions")]
    public List<SetVersionWire> Versions { get; init; } = [];
}

public sealed class SetVersionWire
{
    [JsonProperty("version_no")]
    public int VersionNo { get; init; }

    [JsonProperty("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Null for a version no player uploaded (an admin's stem cut).</summary>
    [JsonProperty("uploader")]
    public SetVersionUploaderWire? Uploader { get; init; }

    [JsonProperty("files")]
    public List<MapReviewCopyFileWire> Files { get; init; } = [];
}

public sealed class SetVersionUploaderWire
{
    [JsonProperty("id")]
    public long Id { get; init; }

    [JsonProperty("username")]
    public string Username { get; init; } = string.Empty;
}
