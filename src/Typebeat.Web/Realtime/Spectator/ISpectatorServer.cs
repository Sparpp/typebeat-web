namespace Typebeat.Web.Realtime.Spectator;

/// <summary>
/// The part of the game's <c>Online/Spectator/ISpectatorServer.cs</c> this server serves: the V2 play
/// session methods and watching. The obsoleted V1 trio is not offered, because no type!beat build
/// ever called it (the fork's <c>OnlineSpectatorClient</c> calls only the V2 names).
/// </summary>
public interface ISpectatorServer
{
    Task BeginPlaySessionV2(long? scoreToken, SpectatorState state);

    Task SendFrameDataV2(long? scoreToken, FrameDataBundle data);

    Task EndPlaySessionV2(long? scoreToken, SpectatedUserState finalState);

    Task StartWatchingUser(int userId);

    Task EndWatchingUser(int userId);
}
