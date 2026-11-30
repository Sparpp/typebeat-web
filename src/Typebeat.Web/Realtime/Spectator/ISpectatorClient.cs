namespace Typebeat.Web.Realtime.Spectator;

/// <summary>
/// MIRROR of the game's <c>Online/Spectator/ISpectatorClient.cs</c>: the methods the spectator hub
/// calls on a client. SignalR sends each by its method name, so the names are the wire.
/// </summary>
public interface ISpectatorClient : IStatefulUserHubClient
{
    Task UserBeganPlaying(int userId, SpectatorState state);

    Task UserFinishedPlaying(int userId, SpectatorState state);

    Task UserSentFrames(int userId, FrameDataBundle data);

    Task UserScoreProcessed(int userId, long scoreId);

    Task UserStartedWatching(SpectatorUser[] user);

    Task UserEndedWatching(int userId);
}
