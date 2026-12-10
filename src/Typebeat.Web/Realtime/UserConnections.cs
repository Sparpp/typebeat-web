namespace Typebeat.Web.Realtime;

/// <summary>
/// Which connection is a user's CURRENT one on each hub. One connection per user per hub: a newer
/// connection replaces the older one (which <see cref="StatefulUserHub{TClient}"/> then asks to
/// disconnect and cleans up after), and <see cref="StaleConnectionFilter"/> refuses every call that
/// still arrives on a replaced connection, so it can never act on state that is no longer its own.
/// The hub's type is the key's first half, so the spectator and multiplayer hubs are independent.
/// </summary>
public sealed class UserConnections
{
    private readonly Dictionary<(Type Hub, int UserId), string> current = new();

    /// <summary>Makes <paramref name="connectionId"/> the user's current connection; returns the one it replaced, if any.</summary>
    public string? Register(Type hub, int userId, string connectionId)
    {
        lock (current)
        {
            current.TryGetValue((hub, userId), out string? previous);
            current[(hub, userId)] = connectionId;

            return previous == connectionId ? null : previous;
        }
    }

    /// <summary>The user's current connection to <paramref name="hub"/>, or null when they have none.</summary>
    public string? CurrentOf(Type hub, int userId)
    {
        lock (current)
            return current.TryGetValue((hub, userId), out string? id) ? id : null;
    }

    public bool IsCurrent(Type hub, int userId, string connectionId)
    {
        lock (current)
            return current.TryGetValue((hub, userId), out string? id) && id == connectionId;
    }

    /// <summary>Forgets the connection if it is still the current one; says whether it was.</summary>
    public bool Unregister(Type hub, int userId, string connectionId)
    {
        lock (current)
        {
            if (!current.TryGetValue((hub, userId), out string? id) || id != connectionId)
                return false;

            current.Remove((hub, userId));
            return true;
        }
    }
}
