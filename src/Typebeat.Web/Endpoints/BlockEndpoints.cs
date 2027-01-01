using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The game's block list (<see cref="Blocks"/>), in osu-web's routes and shapes:
///
///  - <c>GET /api/v2/blocks</c> (GetBlocksRequest, fetched at login and after every change): everyone the caller
///    has blocked, each an APIRelation of <c>relation_type</c> block with its target.
///  - <c>POST /api/v2/blocks?target={id}</c> (BlockUserRequest).
///  - <c>DELETE /api/v2/blocks/{id}</c> (UnblockUserRequest).
///
/// <para>Both changes answer with the list as it then stands. Blocking a player already blocked, unblocking one
/// who is not, and blocking oneself change nothing. A restricted or deleted account is not listed and cannot be
/// blocked, as it cannot be followed (<see cref="FriendEndpoints"/>); a block of one is kept, and listed again if
/// the restriction is lifted.</para>
/// </summary>
public static class BlockEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/blocks", ListAsync).RequireBearer();
        app.MapPost("/api/v2/blocks", AddAsync).RequireBearer();
        app.MapDelete("/api/v2/blocks/{targetId:long}", RemoveAsync).RequireBearer();
    }

    private static async Task<IResult> ListAsync(HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);
        return await listAsync(conn, ctx);
    }

    private static async Task<IResult> AddAsync(HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();

        if (!long.TryParse(ctx.Request.Query["target"], out long targetId))
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, "target is required");

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (targetId != user.Id)
        {
            bool blockable = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM users WHERE id = @targetId AND NOT restricted AND deleted_at IS NULL)",
                new { targetId }, cancellationToken: ctx.RequestAborted));

            if (!blockable)
                return WireJson.Error(StatusCodes.Status404NotFound, "user not found");

            await Blocks.AddAsync(conn, user.Id, targetId, ctx.RequestAborted);
        }

        return await listAsync(conn, ctx);
    }

    private static async Task<IResult> RemoveAsync(long targetId, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        await Blocks.RemoveAsync(conn, ctx.AuthedUser().Id, targetId, ctx.RequestAborted);
        return await listAsync(conn, ctx);
    }

    private static async Task<IResult> listAsync(NpgsqlConnection conn, HttpContext ctx)
    {
        var rows = await conn.QueryAsync<BlockRow>(new CommandDefinition(
            blocks_sql, new { userId = ctx.AuthedUser().Id }, cancellationToken: ctx.RequestAborted));

        return WireJson.Ok(rows.Select(r => new RelationWire
        {
            TargetId = r.TargetId,
            RelationType = "block",
            Mutual = false,
            Target = FriendUserWire.For(ctx, r.TargetId, r.Username, r.CountryCode, r.AvatarKey, r.CoverKey, r.LastVisit, r.GlobalRank),
        }).ToList());
    }

    /// <summary>The pp rank is the profile's, joined from outside so its window ranks the whole board.</summary>
    private static readonly string blocks_sql =
        $"""
         SELECT u.id AS TargetId, u.username::text AS Username, u.country_code::text AS CountryCode, u.avatar_key AS AvatarKey,
                u.cover_key AS CoverKey, u.last_visit AS LastVisit, r.global_rank AS GlobalRank
         FROM user_blocks b
         JOIN users u ON u.id = b.target_id
         LEFT JOIN ({PpRanking.RankedTotalsSql}) r ON r.user_id = u.id
         WHERE b.user_id = @userId AND NOT u.restricted AND u.deleted_at IS NULL
         ORDER BY b.created_at DESC, u.id
         """;

    private sealed class BlockRow
    {
        public long TargetId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string CountryCode { get; set; } = "XX";
        public string? AvatarKey { get; set; }
        public string? CoverKey { get; set; }
        public DateTime? LastVisit { get; set; }
        public long? GlobalRank { get; set; }
    }
}
