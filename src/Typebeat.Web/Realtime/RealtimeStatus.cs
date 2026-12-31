using Newtonsoft.Json;
using Typebeat.Web.Realtime.Multiplayer;
using Typebeat.Web.Realtime.Spectator;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Realtime;

/// <summary>
/// <c>GET /api/v2/realtime/status</c>: what a restart of this app would end right now, so the owner's
/// ship script can warn before a deploy (the hubs' state is memory, and a deploy swaps the one
/// container, which drops every connection: a match in progress ends and its players land in the
/// lounge disconnected, a watched play's watchers lose it). Counts only, never an identity: public and
/// anonymous like <c>/health</c>, read from memory with no database round trip, and never stored by a
/// cache. <c>/health</c> itself stays the plain text its keyword monitor and CI's health check read.
///
/// <code>
/// {"open_rooms":1,"users_in_rooms":2,"users_in_gameplay":2,"live_spectator_sessions":3,"watched_spectator_sessions":1}
/// </code>
///
/// <list type="bullet">
/// <item><c>open_rooms</c>, <c>users_in_rooms</c>: the live multiplayer rooms and the users in them.</item>
/// <item><c>users_in_gameplay</c>: room users in WaitingForLoad, Loaded, ReadyForGameplay or Playing, or in a running Versus match,
/// the ones whose match a restart ends. The number to warn on.</item>
/// <item><c>live_spectator_sessions</c>: plays streaming to the spectator hub now. Every signed-in
/// client streams its solo plays, watched or not, and a solo play survives a deploy (its score is
/// submitted over REST), so this alone is no reason to wait.</item>
/// <item><c>watched_spectator_sessions</c>: those of them someone is watching, whose watchers a
/// restart cuts off.</item>
/// </list>
/// </summary>
public sealed class RealtimeStatus
{
    public const string PATH = "/api/v2/realtime/status";

    [JsonProperty("open_rooms")]
    public int OpenRooms { get; init; }

    [JsonProperty("users_in_rooms")]
    public int UsersInRooms { get; init; }

    [JsonProperty("users_in_gameplay")]
    public int UsersInGameplay { get; init; }

    [JsonProperty("live_spectator_sessions")]
    public int LiveSpectatorSessions { get; init; }

    [JsonProperty("watched_spectator_sessions")]
    public int WatchedSpectatorSessions { get; init; }

    public static RealtimeStatus Of(MultiplayerRooms rooms, SpectatorRegistry spectators)
    {
        var (openRooms, usersInRooms, usersInGameplay) = rooms.Activity();
        var (liveSessions, watchedSessions) = spectators.Activity();

        return new RealtimeStatus
        {
            OpenRooms = openRooms,
            UsersInRooms = usersInRooms,
            UsersInGameplay = usersInGameplay,
            LiveSpectatorSessions = liveSessions,
            WatchedSpectatorSessions = watchedSessions,
        };
    }

    public static void Map(IEndpointRouteBuilder app)
        => app.MapGet(PATH, (HttpContext ctx, MultiplayerRooms rooms, SpectatorRegistry spectators) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return WireJson.Ok(Of(rooms, spectators));
        });
}
