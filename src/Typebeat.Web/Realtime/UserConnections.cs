namespace Typebeat.Web.Realtime;

/// <summary>
/// Which connection is a user's CURRENT one on each hub. One connection per user per hub: a newer
/// connection replaces the older one (which <see cref="StatefulUserHub{TClient}"/> then asks to
/// disconnect and cleans up after), and <see cref="StaleConnectionFilter"/> refuses every call that
/// still arrives on a replaced connection, so it can never act on state that is no longer its own.
/// The hub's type is the key's first half, so the spectator and multiplayer hubs are independent.
///
/// <para>The one exception is the game on /play, which the website's sign-in signs in by itself: it
/// never replaces an installed game's connection, which a replaced game takes as its account being used
/// elsewhere and signs itself out over. An installed game replaces it like any older connection.</para>
/// </summary>
public sealed class UserConnections
{
    private readonly record struct Connection(string Id, bool WebClient);

    private readonly Dictionary<(Type Hub, int UserId), Connection> current = new();

    /// <summary>
    /// Makes <paramref name="connectionId"/> the user's current connection; returns the one it replaced, if any.
    /// A <paramref name="webClient"/> leaves an installed game's in place and is then not current
    /// (<see cref="IsCurrent"/>).
    /// </summary>
    public string? Register(Type hub, int userId, string connectionId, bool webClient = false)
    {
        lock (current)
        {
            if (current.TryGetValue((hub, userId), out var previous) && webClient && !previous.WebClient)
                return null;

            current[(hub, userId)] = new Connection(connectionId, webClient);

            return previous.Id == connectionId ? null : previous.Id;
        }
    }

    /// <summary>The user's current connection to <paramref name="hub"/>, or null when they have none.</summary>
    public string? CurrentOf(Type hub, int userId)
    {
        lock (current)
            return current.TryGetValue((hub, userId), out var connection) ? connection.Id : null;
    }

    public bool IsCurrent(Type hub, int userId, string connectionId)
        => CurrentOf(hub, userId) == connectionId;

    /// <summary>Whether the user's current connection to <paramref name="hub"/> is an installed game's.</summary>
    public bool HeldByInstalledGame(Type hub, int userId)
    {
        lock (current)
            return current.TryGetValue((hub, userId), out var connection) && !connection.WebClient;
    }

    /// <summary>Forgets the connection if it is still the current one; says whether it was.</summary>
    public bool Unregister(Type hub, int userId, string connectionId)
    {
        lock (current)
        {
            if (!current.TryGetValue((hub, userId), out var connection) || connection.Id != connectionId)
                return false;

            current.Remove((hub, userId));
            return true;
        }
    }
}
