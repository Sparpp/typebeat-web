using Microsoft.AspNetCore.SignalR;
using Typebeat.Web.Realtime.Metadata;
using Typebeat.Web.Realtime.Multiplayer;
using Typebeat.Web.Realtime.Spectator;
using Typebeat.Web.Social;

namespace Typebeat.Web.Realtime;

/// <summary>
/// The SignalR hubs hosted inside this app, at <c>/signalr/spectator</c>, <c>/signalr/multiplayer</c> and
/// <c>/signalr/metadata</c> (presence and the beatmap change feed), the URLs the game's <c>TypebeatEndpointConfiguration</c> names. In memory,
/// because the app is one container: no backplane, no second service.
///
/// <list type="bullet">
/// <item>MessagePack ONLY, with <see cref="SignalRUnionWorkaroundResolver.OPTIONS"/>, exactly what
/// the game's <c>HubClientConnector</c> builds; the JSON protocol SignalR offers by default is
/// switched off, because no client speaks it and the mirrored DTOs are only held to the wire in
/// MessagePack.</item>
/// <item>Every connection is a signed-in player (<see cref="RealtimeAuth"/>), one per user per hub
/// (<see cref="UserConnections"/>, <see cref="StaleConnectionFilter"/>).</item>
/// <item>What a restart would end is readable, in counts, at <see cref="RealtimeStatus.PATH"/>.</item>
/// </list>
///
/// The DTOs are MIRRORS of the game's (this app never references a game assembly), held to the
/// game's own types by WireCompat.
/// </summary>
public static class RealtimeExtensions
{
    public const string MESSAGEPACK_PROTOCOL = "messagepack";

    public static IServiceCollection AddTypebeatRealtime(this IServiceCollection services)
    {
        services.AddSignalR(o =>
            {
                o.SupportedProtocols = [MESSAGEPACK_PROTOCOL];
                o.AddFilter<StaleConnectionFilter>();
            })
            .AddMessagePackProtocol(o => o.SerializerOptions = SignalRUnionWorkaroundResolver.OPTIONS);

        services.AddSingleton<UserConnections>();
        services.AddSingleton<IUserRestrictions, PgUserRestrictions>();
        services.AddSingleton<ISpectatorFanout, HubContextSpectatorFanout>();
        services.AddSingleton<SpectatorRegistry>();
        services.AddSingleton<ScoreProcessedNotifier>();

        services.AddSingleton<IMultiplayerFanout, HubContextMultiplayerFanout>();
        services.AddSingleton<IMultiplayerStore, PgMultiplayerStore>();
        services.AddSingleton<IVersusCards, VersusCards>();
        services.AddSingleton<MultiplayerRooms>();
        services.AddHostedService<MultiplayerRoomJanitor>();
        services.AddHostedService<VersusQueueTicker>();

        services.AddSingleton<IFriendships, PgFriendships>();
        services.AddSingleton<IMetadataFanout, HubContextMetadataFanout>();
        services.AddSingleton<PresenceRegistry>();
        services.AddSingleton<BeatmapChangeFeed>();
        services.AddHostedService<BeatmapChangeFeedPoller>();
        services.AddHostedService<PresenceSampler>();

        return services;
    }

    public static void MapTypebeatRealtime(this IEndpointRouteBuilder app)
    {
        app.MapHub<SpectatorHub>(SpectatorHub.PATH);
        app.MapHub<MultiplayerHub>(MultiplayerHub.PATH);
        app.MapHub<MetadataHub>(MetadataHub.PATH);
        RealtimeStatus.Map(app);
    }
}
