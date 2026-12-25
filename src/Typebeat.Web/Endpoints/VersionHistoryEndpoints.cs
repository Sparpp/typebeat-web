using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Social;
using Typebeat.Web.Storage;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// A set's upload history, read only. Not a download, and a caller who may not see it gets the 404 of a set that does
/// not exist.
/// </summary>
public static class VersionHistoryEndpoints
{
    private const int max_versions = 200;

    // 200 versions of 2,000 files with long names would be hundreds of megabytes.
    private const int max_listed_bytes = 4_000_000;

    // The game asks for the list once each time the history is opened.
    public static readonly FixedWindowLimiter ListLimiter = new(30, TimeSpan.FromMinutes(5));

    // Above the 2,000 files a version may hold: going back to one may need them all, and starts over when refused.
    public static readonly FixedWindowLimiter FileLimiter = new(2500, TimeSpan.FromMinutes(5));

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/beatmapsets/{setId:long}/versions", ListAsync).RequireBearer();
        // The hash is checked in the handler, so a malformed one is the same 404 as an unlisted one.
        app.MapGet("/api/v2/beatmapsets/{setId:long}/versions/{versionNo:int}/files/{sha256}", FileAsync).RequireBearer();
    }

    private static async Task<bool> maySeeAsync(NpgsqlConnection conn, long setId, AuthedUser user, CancellationToken ct)
    {
        var set = await MapReviews.FindSetAsync(conn, setId, null, forShare: false, ct);

        return set != null
               && BeatmapsetEndpoints.IsVisibleTo(set.Status, set.OwnerId, user.Id)
               && (user.Id == set.OwnerId || user.CanReviewMaps || await Collaborators.HasAcceptedAsync(conn, setId, user.Id, null, ct));
    }

    private static async Task<IResult> ListAsync(long setId, HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        await using var conn = await db.OpenAsync(ct);

        if (!await maySeeAsync(conn, setId, user, ct))
            return notFound();

        if (!allow(ListLimiter, user))
            return tooFast();

        long listed = 0;

        // Six bytes is the most JSON makes of one byte of a name.
        var versions = (await conn.QueryAsync<(long Id, int VersionNo, DateTime CreatedAt, long? UploaderId, string? Username, long ListedBytes)>(new CommandDefinition(
            """
            SELECT sv.id, sv.version_no, sv.created_at, u.id, u.username,
                   (SELECT coalesce(sum(102 + 6 * octet_length(vf.filename)), 0) FROM version_files vf WHERE vf.version_id = sv.id)
            FROM set_versions sv
            LEFT JOIN users u ON u.id = sv.uploader_id
            WHERE sv.set_id = @setId
            ORDER BY sv.version_no DESC
            LIMIT @limit
            """,
            new { setId, limit = max_versions }, cancellationToken: ct)))
            .TakeWhile((v, i) => (listed += v.ListedBytes) <= max_listed_bytes || i == 0).ToList();

        var files = (await conn.QueryAsync<(long VersionId, string Filename, byte[] Sha256, long Size)>(new CommandDefinition(
            """
            SELECT vf.version_id, vf.filename, vf.sha256, f.size
            FROM version_files vf
            JOIN files f ON f.sha256 = vf.sha256
            WHERE vf.version_id = ANY(@ids)
            ORDER BY vf.filename
            """,
            new { ids = versions.Select(v => v.Id).ToArray() }, cancellationToken: ct)))
            .ToLookup(f => f.VersionId,
                f => new MapReviewCopyFileWire { Filename = f.Filename, Sha256 = Convert.ToHexStringLower(f.Sha256), Size = f.Size });

        CachePolicies.DoNotStore(ctx);

        return WireJson.Ok(new SetVersionListWire
        {
            Versions = versions.Select(v => new SetVersionWire
            {
                VersionNo = v.VersionNo,
                CreatedAt = v.CreatedAt,
                Uploader = v.UploaderId is { } id ? new SetVersionUploaderWire { Id = id, Username = v.Username! } : null,
                Files = files[v.Id].ToList(),
            }).ToList(),
        });
    }

    private static async Task<IResult> FileAsync(long setId, int versionNo, string sha256, HttpContext ctx, Db db, IFileStore store)
    {
        var user = ctx.AuthedUser();
        var ct = ctx.RequestAborted;

        byte[]? hash = MapReviews.ParseSha256(sha256);

        await using (var conn = await db.OpenAsync(ct))
        {
            if (!await maySeeAsync(conn, setId, user, ct) || hash == null)
                return notFound();

            bool listed = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM set_versions sv
                    JOIN version_files vf ON vf.version_id = sv.id
                    WHERE sv.set_id = @setId AND sv.version_no = @versionNo AND vf.sha256 = @hash)
                """,
                new { setId, versionNo, hash }, cancellationToken: ct));

            if (!listed)
                return notFound();
        }

        if (!allow(FileLimiter, user))
            return tooFast();

        Stream content;

        try
        {
            content = await store.OpenBlobReadAsync(hash, ct);
        }
        catch (FileNotFoundException)
        {
            return notFound();
        }
        catch (IOException)
        {
            return WireJson.Unavailable(MapReviews.FilesUnavailableMessage, retryAfterSeconds: 30);
        }

        CachePolicies.DoNotStore(ctx);

        // The stream is disposed once it has been sent.
        return Results.Stream(content, "application/octet-stream");
    }

    private static bool allow(FixedWindowLimiter limiter, AuthedUser user)
        => limiter.Allow(user.Id.ToString(CultureInfo.InvariantCulture));

    private static IResult notFound() => WireJson.Error(StatusCodes.Status404NotFound, MapReviews.NotFoundMessage);

    private static IResult tooFast() => WireJson.Error(StatusCodes.Status429TooManyRequests, MapReviews.TooFastMessage);
}
