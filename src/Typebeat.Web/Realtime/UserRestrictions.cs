using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;

namespace Typebeat.Web.Realtime;

/// <summary>
/// Whether a player is restricted NOW. A hub connection is only checked as it signs in
/// (<see cref="RealtimeAuth"/>), and it can live for hours, so the actions the game's server guards
/// against restriction (creating or joining a room, starting to watch someone) read it again at the
/// moment they run, as osu-server-spectator's <c>IsUserRestrictedAsync</c> does. Production is
/// <see cref="PgUserRestrictions"/>; the in-memory registry tests use a set of their own.
/// </summary>
public interface IUserRestrictions
{
    /// <summary>True for a restricted account. An id with no account is not restricted, as upstream.</summary>
    Task<bool> IsRestrictedAsync(int userId);

    /// <summary>True for an account that has to link a Discord account first (<see cref="DiscordRequirement"/>).</summary>
    Task<bool> NeedsDiscordAsync(int userId) => Task.FromResult(false);

    /// <summary>
    /// The restricted ones among <paramref name="userIds"/>, for a hub that must leave several players
    /// out at once (the metadata hub's presence snapshot). One call per id unless overridden.
    /// </summary>
    async Task<IReadOnlySet<int>> RestrictedAmongAsync(IReadOnlyCollection<int> userIds)
    {
        var restricted = new HashSet<int>();

        foreach (int id in userIds)
        {
            if (await IsRestrictedAsync(id))
                restricted.Add(id);
        }

        return restricted;
    }
}

/// <summary>The production <see cref="IUserRestrictions"/>: <c>users.restricted</c>.</summary>
public sealed class PgUserRestrictions(Db db, DiscordRequirement discord) : IUserRestrictions
{
    public async Task<bool> NeedsDiscordAsync(int userId)
    {
        if (!discord.Required)
            return false;

        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<bool>(
            $"SELECT NOT {DiscordRequirement.SATISFIED_SQL} FROM users u WHERE u.id = @userId",
            new { userId = (long)userId });
    }

    public async Task<bool> IsRestrictedAsync(int userId)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<bool>(
            "SELECT COALESCE((SELECT restricted FROM users WHERE id = @userId), false)",
            new { userId = (long)userId });
    }

    public async Task<IReadOnlySet<int>> RestrictedAmongAsync(IReadOnlyCollection<int> userIds)
    {
        if (userIds.Count == 0)
            return new HashSet<int>();

        await using var conn = await db.OpenAsync();

        var ids = await conn.QueryAsync<long>(
            "SELECT id FROM users WHERE id = ANY(@ids) AND restricted",
            new { ids = userIds.Select(id => (long)id).ToArray() });

        return ids.Select(id => (int)id).ToHashSet();
    }
}
