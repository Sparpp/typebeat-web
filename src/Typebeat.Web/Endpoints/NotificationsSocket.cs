using System.Net.WebSockets;
using System.Text;
using Typebeat.Web.Auth;
using Typebeat.Web.Chat;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The /ws/notifications websocket the client connects to after reading notification_endpoint
/// from GET /api/v2/notifications (WebSocketNotificationsClient). The server pushes room chat down it
/// (<c>chat.channel.join</c>, <c>chat.channel.part</c>, <c>chat.message.new</c>; see
/// <see cref="NotificationSockets"/> and <see cref="RoomChat"/>) once the client has sent
/// <c>chat.start</c>, as osu-notification-server does. Nothing else is pushed yet; this is also the
/// future force-logout channel (a <c>{"event":"logout"}</c> frame signs the user out client-side).
///
/// Crucially we never initiate a close: the client's read loop treats a server Close frame as an
/// error and reconnects with backoff. We only complete the handshake once the client closes. The one
/// exception is the site stopping, which drops the socket: the server waits for every open connection
/// before it exits, so an idle one would hold a deploy up for the whole shutdown timeout.
/// </summary>
public static class NotificationsSocket
{
    /// <summary>The largest client frame read; the client only ever sends <c>chat.start</c> and <c>chat.end</c>.</summary>
    private const int max_inbound_bytes = 4096;

    /// <summary>
    /// How often a keep-alive goes down a socket. It is quiet unless somebody chats, the proxy in front of the site cuts
    /// off a socket that has been silent for 100 seconds, and a browser cannot send one (the installed game does, every
    /// 30 seconds). It has to be asked for here: AddSignalR turns it off for the whole app, its hubs having their own.
    /// </summary>
    private static readonly TimeSpan keep_alive_interval = TimeSpan.FromSeconds(30);

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/ws/notifications", async (HttpContext ctx, NotificationSockets sockets, IHostApplicationLifetime lifetime) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            // The client authenticates the upgrade with an "Authorization: Bearer {token}" header
            // (WebSocketNotificationsClientConnector), or, from a browser, which cannot set headers on a
            // WebSocket, with the access_token query the realtime hubs take. Reject the handshake if it
            // doesn't resolve.
            var user = await Realtime.RealtimeAuth.ResolveAsync(ctx);
            if (user == null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            using var socket = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = keep_alive_interval });
            var connection = sockets.Open(user.Id);

            using var ending = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
            using var sending = CancellationTokenSource.CreateLinkedTokenSource(ending.Token);
            var pump = connection.PumpAsync(
                (json, ct) => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct),
                sending.Token);

            try
            {
                await readUntilClosed(socket, connection, ending.Token);
            }
            finally
            {
                // Stop sending before the close handshake: a socket takes one send at a time.
                sockets.Close(connection);
                await sending.CancelAsync();
                await pump;
            }

            await closeQuietly(socket);
        });
    }

    /// <summary>Reads frames until the client closes or <paramref name="ct"/> fires, handing each text message to the connection.</summary>
    private static async Task readUntilClosed(WebSocket socket, NotificationSockets.Connection connection, CancellationToken ct)
    {
        byte[] buffer = new byte[max_inbound_bytes];
        int length = 0;

        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct);

                if (result.MessageType == WebSocketMessageType.Close)
                    return;

                length += result.Count;

                if (!result.EndOfMessage)
                {
                    // A frame larger than anything the client sends is not one of its messages: drop it.
                    if (length == buffer.Length)
                        length = 0;

                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                    connection.Received(Encoding.UTF8.GetString(buffer, 0, length));

                length = 0;
            }
        }
        catch (OperationCanceledException)
        {
            // Request aborted / server shutting down, nothing to do.
        }
        catch (WebSocketException)
        {
            // Abrupt client disconnect (no clean close frame). The socket is disposed by `using`.
        }
    }

    /// <summary>Completes the close handshake the client started, if the socket is still in a state to.</summary>
    private static async Task closeQuietly(WebSocket socket)
    {
        if (socket.State != WebSocketState.CloseReceived)
            return;

        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
        }
        catch (WebSocketException)
        {
        }
    }
}
