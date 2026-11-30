namespace Typebeat.Web.Realtime;

/// <summary>MIRROR of the game's <c>Online/IStatefulUserHubClient.cs</c>: what every hub here may call on a client.</summary>
public interface IStatefulUserHubClient
{
    Task DisconnectRequested();

    Task ServerShuttingDown();
}
