using Microsoft.AspNetCore.SignalR;

namespace Typebeat.Web.Realtime.Spectator;

/// <summary>
/// Where <see cref="SpectatorRegistry"/> sends what it sends: one connection, several, or every
/// connection of one user. Production goes through the hub context; the registry's tests record.
/// </summary>
public interface ISpectatorFanout
{
    ISpectatorClient Connection(string connectionId);

    ISpectatorClient Connections(IReadOnlyList<string> connectionIds);

    ISpectatorClient User(int userId);
}

/// <summary>The production <see cref="ISpectatorFanout"/>, over the spectator hub's context.</summary>
public sealed class HubContextSpectatorFanout(IHubContext<SpectatorHub, ISpectatorClient> hub) : ISpectatorFanout
{
    public ISpectatorClient Connection(string connectionId) => hub.Clients.Client(connectionId);

    public ISpectatorClient Connections(IReadOnlyList<string> connectionIds) => hub.Clients.Clients(connectionIds);

    public ISpectatorClient User(int userId) => hub.Clients.User(userId.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
