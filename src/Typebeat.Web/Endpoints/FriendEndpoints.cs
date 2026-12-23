using System.Globalization;
using Dapper;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Scoring;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The game's friends list, which on this server IS the website's player follows (<c>user_follows</c>, kind
/// <c>'user'</c>): following someone on the site makes them a friend in game and the reverse.
///
///  - <c>GET /api/v2/friends</c> (GetFriendsRequest, fetched at login): everyone the caller follows.
///  - <c>POST /api/v2/friends?target={id}</c> (AddFriendRequest, the profile header's follow button).
///  - <c>DELETE /api/v2/friends/{id}</c> (DeleteFriendRequest).
///
/// <para>
/// A relation is <c>mutual</c> when the target follows the caller back. Restricted accounts are delisted on both
/// sides, as on the website: they are not listed, and cannot be followed; a restricted caller's bearer resolves to
/// nobody, so it cannot add either. Adding is limited by <see cref="Friends"/> (a list of at most
/// <see cref="Friends.MAX_FRIENDS"/>, and <see cref="Friends.ADDS_PER_WINDOW"/> new friends per
/// <see cref="Friends.ADD_WINDOW"/>), refused with osu-web's 422 for a full list and a 429 for the rate, each with
/// an <c>error</c> the game shows.
/// </para>
///
/// <para>
/// Each relation's <c>target</c> is the compact user of osu-web's list includes, as the dashboard's friend panels
/// read it: the cover they draw behind the card, <c>last_visit</c> (their default sort) and the pp rank (their
/// rank sort and the rank they print), beside the id, name, country and avatar every compact user carries.
/// </para>
/// </summary>
public static class FriendEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/friends", ListAsync).RequireBearer();
        app.MapPost("/api/v2/friends", AddAsync).RequireBearer();
        app.MapDelete("/api/v2/friends/{targetId:long}", RemoveAsync).RequireBearer();
    }

    private static async Task<IResult> ListAsync(HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        var rows = await relationsAsync(conn, ctx.AuthedUser().Id, targetId: null, ctx.RequestAborted);
        return WireJson.Ok(rows.Select(r => toWire(r, ctx)).ToList());
    }

    private static async Task<IResult> AddAsync(HttpContext ctx, Db db)
    {
        var user = ctx.AuthedUser();

        if (!long.TryParse(ctx.Request.Query["target"], out long targetId))
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, "target is required");

        // The table's CHECK would otherwise turn this into a 500.
        if (targetId == user.Id)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, "cannot follow yourself");

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        bool followable = await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM users WHERE id = @targetId AND NOT restricted AND deleted_at IS NULL)",
            new { targetId });

        if (!followable)
            return WireJson.Error(StatusCodes.Status404NotFound, "user not found");

        switch (await Friends.CheckAddAsync(conn, user.Id, targetId, ctx.RequestAborted))
        {
            case Friends.AddRefusal.TooMany:
                return WireJson.Error(StatusCodes.Status422UnprocessableEntity, Friends.TOO_MANY_MESSAGE);

            case Friends.AddRefusal.RateLimited:
                return WireJson.Error(StatusCodes.Status429TooManyRequests, Friends.RATE_LIMITED_MESSAGE);
        }

        await Follows.SetAsync(conn, user.Id, targetId, Follows.UserKind, on: true, ctx.RequestAborted);

        var relation = (await relationsAsync(conn, user.Id, targetId, ctx.RequestAborted)).Single();
        return WireJson.Ok(new { user_relation = toWire(relation, ctx) });
    }

    private static async Task<IResult> RemoveAsync(long targetId, HttpContext ctx, Db db)
    {
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        await Follows.SetAsync(conn, ctx.AuthedUser().Id, targetId, Follows.UserKind, on: false, ctx.RequestAborted);
        return WireJson.Ok(new { });
    }

    /// <summary>The caller's follows (or the one to <paramref name="targetId"/>), with whether each follows back.</summary>
    private static async Task<List<RelationRow>> relationsAsync(NpgsqlConnection conn, long userId, long? targetId, CancellationToken ct)
        => (await conn.QueryAsync<RelationRow>(new CommandDefinition(
            relations_sql, new { userId, targetId }, cancellationToken: ct))).ToList();

    /// <summary>
    /// The pp rank is <see cref="PpRanking.RankedTotalsSql"/>'s, the one the profile serves, joined from outside so
    /// its window ranks the whole board (as the users batch does).
    /// </summary>
    private static readonly string relations_sql =
        $"""
         SELECT u.id AS TargetId, u.username::text AS Username, u.country_code::text AS CountryCode, u.avatar_key AS AvatarKey,
                u.cover_key AS CoverKey, u.last_visit AS LastVisit, r.global_rank AS GlobalRank,
                EXISTS (SELECT 1 FROM user_follows back
                        WHERE back.follower_id = u.id AND back.followee_id = @userId AND back.kind = 'user') AS Mutual
         FROM user_follows f
         JOIN users u ON u.id = f.followee_id
         LEFT JOIN ({PpRanking.RankedTotalsSql}) r ON r.user_id = u.id
         WHERE f.follower_id = @userId AND f.kind = 'user' AND NOT u.restricted AND u.deleted_at IS NULL
           AND (@targetId::bigint IS NULL OR u.id = @targetId)
         ORDER BY f.created_at DESC, u.id
         """;

    private static RelationWire toWire(RelationRow r, HttpContext ctx) => new()
    {
        TargetId = r.TargetId,
        Mutual = r.Mutual,
        Target = FriendUserWire.For(ctx, r.TargetId, r.Username, r.CountryCode, r.AvatarKey, r.CoverKey, r.LastVisit, r.GlobalRank),
    };

    private sealed class RelationRow
    {
        public long TargetId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string CountryCode { get; set; } = "XX";
        public string? AvatarKey { get; set; }
        public string? CoverKey { get; set; }
        public DateTime? LastVisit { get; set; }
        public long? GlobalRank { get; set; }
        public bool Mutual { get; set; }
    }
}

/// <summary>The client's APIRelation.</summary>
public sealed class RelationWire
{
    [JsonProperty("target_id")]
    public long TargetId { get; init; }

    /// <summary>Binds to the client's RelationType by member name.</summary>
    [JsonProperty("relation_type")]
    public string RelationType { get; init; } = "friend";

    [JsonProperty("mutual")]
    public bool Mutual { get; init; }

    [JsonProperty("target")]
    public FriendUserWire? Target { get; init; }
}

/// <summary>
/// A friend as the client's APIUser reads it in the friends list: the compact user plus osu-web's list includes
/// this server has (cover, last visit, the ruleset statistics' rank). No presence here: that is the metadata hub's.
/// The players a user search finds are sent the same way (<see cref="UserSearchEndpoints"/>).
/// </summary>
public sealed class FriendUserWire
{
    public static FriendUserWire For(HttpContext ctx, long id, string username, string countryCode, string? avatarKey, string? coverKey, DateTime? lastVisit, long? globalRank)
    {
        string scheme = ctx.Request.Scheme, host = ctx.Request.Host.Value ?? string.Empty;
        string? cover = coverKey is null ? null : $"{scheme}://{host}/{coverKey}";

        return new FriendUserWire
        {
            Id = id,
            Username = username,
            CountryCode = countryCode,
            AvatarUrl = UserWire.AvatarUrl(scheme, host, avatarKey),
            CoverUrl = cover ?? string.Empty,
            Cover = new CoverWire { Url = cover, CustomUrl = cover },
            LastVisit = lastVisit is { } seen ? DateTime.SpecifyKind(seen, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture) : null,
            Statistics = UserWire.RulesetStatistics(globalRank),
        };
    }

    [JsonProperty("id")]
    public long Id { get; init; }

    [JsonProperty("username")]
    public string Username { get; init; } = string.Empty;

    [JsonProperty("country_code")]
    public string CountryCode { get; init; } = "XX";

    [JsonProperty("avatar_url")]
    public string? AvatarUrl { get; init; }

    /// <summary>As the profile sends it: the client reads <see cref="Cover"/> over this, so both carry the banner.</summary>
    [JsonProperty("cover_url")]
    public string CoverUrl { get; init; } = string.Empty;

    [JsonProperty("cover")]
    public CoverWire Cover { get; init; } = new();

    [JsonProperty("last_visit")]
    public string? LastVisit { get; init; }

    /// <summary><see cref="UserWire.RulesetStatistics"/>: the pp rank and whether there is one.</summary>
    [JsonProperty("statistics")]
    public object? Statistics { get; init; }

    public sealed class CoverWire
    {
        [JsonProperty("url")]
        public string? Url { get; init; }

        [JsonProperty("custom_url")]
        public string? CustomUrl { get; init; }

        [JsonProperty("id")]
        public string? Id { get; init; }
    }
}
