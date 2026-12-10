using System.Collections.Concurrent;
using System.Threading.Channels;
using Newtonsoft.Json;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Chat;

/// <summary>
/// The open <c>/ws/notifications</c> sockets (<see cref="Endpoints.NotificationsSocket"/>), by user, and
/// what the server pushes down them. A pushed event is the client's <c>SocketMessage</c>,
/// <c>{"event": ..., "data": {...}}</c>, sent to every socket the user has open, as osu-notification-server
/// sends one Redis event to each of a user's connections.
///
/// <para>Chat events (any name starting <c>chat.</c>) reach a socket only after it has sent
/// <c>chat.start</c>, and stop again at <c>chat.end</c>: osu-notification-server's <c>chatActive</c> rule,
/// which is what the game's <c>WebSocketChatClient</c> expects (it sends <c>chat.start</c> as soon as it
/// connects, and fetches what it missed through <c>chat/updates</c>).</para>
///
/// <para>A push never waits for the network: each socket has its own queue, drained in order by that
/// socket's own sender (<see cref="Connection.PumpAsync"/>). So a slow client holds up nobody, and the
/// room gate a join or leave runs under is never held across a send.</para>
/// </summary>
public sealed class NotificationSockets
{
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<Connection, byte>> byUser = new();

    /// <summary>Registers a socket that has just been accepted for <paramref name="userId"/>.</summary>
    public Connection Open(long userId)
    {
        var connection = new Connection(userId);
        byUser.GetOrAdd(userId, _ => new ConcurrentDictionary<Connection, byte>())[connection] = 0;
        return connection;
    }

    /// <summary>Forgets a socket that has closed; nothing more is queued for it.</summary>
    public void Close(Connection connection)
    {
        connection.Complete();

        if (byUser.TryGetValue(connection.UserId, out var connections))
            connections.TryRemove(connection, out _);
    }

    /// <summary>How many of the user's sockets are listening for chat (for tests and diagnostics).</summary>
    public int ChatActiveConnections(long userId)
        => byUser.TryGetValue(userId, out var connections) ? connections.Keys.Count(c => c.ChatActive) : 0;

    /// <summary>Queues <paramref name="eventName"/> for every socket of <paramref name="userId"/> that should hear it.</summary>
    public void Push(long userId, string eventName, object data)
    {
        if (!byUser.TryGetValue(userId, out var connections) || connections.IsEmpty)
            return;

        bool isChat = eventName.StartsWith("chat.", StringComparison.Ordinal);
        string json = JsonConvert.SerializeObject(new { @event = eventName, data }, WireJson.Settings);

        foreach (var connection in connections.Keys)
        {
            if (isChat && !connection.ChatActive)
                continue;

            connection.Enqueue(json);
        }
    }

    /// <summary>One accepted socket: its owner, its chat switch and its outgoing queue.</summary>
    public sealed class Connection(long userId)
    {
        public readonly long UserId = userId;

        private readonly Channel<string> outgoing = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        private volatile bool chatActive;

        /// <summary>Whether this socket has asked for chat events (<c>chat.start</c>) and not since stopped (<c>chat.end</c>).</summary>
        public bool ChatActive => chatActive;

        /// <summary>Reads one frame the client sent: <c>chat.start</c> and <c>chat.end</c> switch chat on and off; anything else is ignored.</summary>
        public void Received(string text)
        {
            string? eventName;

            try
            {
                eventName = JsonConvert.DeserializeObject<InboundMessage>(text)?.Event;
            }
            catch (JsonException)
            {
                return;
            }

            if (eventName == "chat.start")
                chatActive = true;
            else if (eventName == "chat.end")
                chatActive = false;
        }

        internal void Enqueue(string json) => outgoing.Writer.TryWrite(json);

        internal void Complete() => outgoing.Writer.TryComplete();

        /// <summary>Sends every queued frame, in order, until the socket closes or <paramref name="ct"/> fires.</summary>
        public async Task PumpAsync(Func<string, CancellationToken, Task> send, CancellationToken ct)
        {
            try
            {
                await foreach (string json in outgoing.Reader.ReadAllAsync(ct))
                    await send(json, ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (System.Net.WebSockets.WebSocketException)
            {
            }
        }

        private sealed class InboundMessage
        {
            [JsonProperty("event")]
            public string? Event { get; set; }
        }
    }
}
