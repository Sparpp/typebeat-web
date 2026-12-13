using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Packages;
using Typebeat.Web.Realtime.Metadata;

namespace Typebeat.Web.Social;

/// <summary>
/// A mapper taking down their own map, and an administrator putting it back (backlog 533). Deleting
/// only moves the set to 'deleted' (066_deleted_status.sql): its files, versions, scores, replays and
/// comments all stay, so a restore brings back the same map with the same boards. Each writes its
/// <c>moderation_actions</c> row in the transaction that moves the status.
/// </summary>
public sealed class BeatmapsetDeletion(Db db, PackageIngest ingest, CacheEviction eviction)
{
    /// <summary>
    /// The statuses a mapper may delete from. Not 'ranked' or 'loved', as on osu!: pp counts only
    /// maps that are ranked now, so deleting one would take it from everybody who played it.
    /// </summary>
    public static bool IsDeletable(string status) => status is "pending" or "wip" or "unranked";

    /// <summary>False, changing nothing, unless <paramref name="actor"/> owns the set and it <see cref="IsDeletable"/>.</summary>
    public async Task<bool> DeleteAsync(AuthedUser? actor, long id, CancellationToken ct)
    {
        if (actor is null)
            return false;

        await using (var conn = await db.OpenAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            string? from = await conn.ExecuteScalarAsync<string?>(
                """
                UPDATE beatmapsets SET status = 'deleted', deleted_from_status = status
                WHERE id = @id AND owner_id = @actorId AND status IN ('pending', 'wip', 'unranked')
                RETURNING deleted_from_status
                """,
                new { id, actorId = actor.Id }, tx);

            if (from is null)
                return false;

            await recordAsync(conn, tx, actor.Id, id, "delete", $"{from} -> deleted");
            // The change feed (backlog 560), last before the commit. A deleted set is never announced
            // (the feed names only sets players can see), but the row keeps the feed's order whole.
            await BeatmapChangeFeed.RecordAsync(conn, tx, id, ct);
            await tx.CommitAsync(ct);
        }

        // The bucket's copies answer anyone holding their address, without asking this server.
        await ingest.UnpublishPackagesAsync(id, CancellationToken.None);
        await eviction.AfterSetStatusAsync(id, actor.Id);
        return true;
    }

    /// <summary>
    /// False, changing nothing, unless <paramref name="actor"/> is an administrator and the set is
    /// deleted. Downloads stream from this server until the next start gives the bucket a copy again.
    /// </summary>
    public async Task<bool> RestoreAsync(AuthedUser? actor, long id, CancellationToken ct)
    {
        if (actor?.IsAdmin != true)
            return false;

        long ownerId;

        await using (var conn = await db.OpenAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            var restored = await conn.QuerySingleOrDefaultAsync<(string Status, long OwnerId)?>(
                """
                UPDATE beatmapsets SET status = COALESCE(deleted_from_status, intended_status), deleted_from_status = NULL
                WHERE id = @id AND status = 'deleted'
                RETURNING status, owner_id
                """,
                new { id }, tx);

            if (restored is not { } set)
                return false;

            ownerId = set.OwnerId;
            await recordAsync(conn, tx, actor.Id, id, "restore", $"deleted -> {set.Status}");
            // The change feed (backlog 560), last before the commit: the restored set is announced again.
            await BeatmapChangeFeed.RecordAsync(conn, tx, id, ct);
            await tx.CommitAsync(ct);
        }

        await eviction.AfterSetStatusAsync(id, ownerId);
        return true;
    }

    private static Task recordAsync(Npgsql.NpgsqlConnection conn, Npgsql.NpgsqlTransaction tx, long actorId, long id, string action, string note)
        => conn.ExecuteAsync(
            "INSERT INTO moderation_actions (actor_id, set_id, action, note) VALUES (@actorId, @id, @action, @note)",
            new { actorId, id, action, note }, tx);
}
