using Dapper;
using Microsoft.AspNetCore.SignalR;
using Typebeat.Web.Data;

namespace Typebeat.Web.Realtime.Spectator;

/// <summary>
/// The spectator hub at <c>/signalr/spectator</c>: the game's <c>OnlineSpectatorClient</c> calls the V2 play session methods while it plays
/// and <c>StartWatchingUser</c>/<c>EndWatchingUser</c> while it watches; the server calls the
/// <see cref="ISpectatorClient"/> methods. All state is in <see cref="SpectatorRegistry"/>; this class
/// checks what needs the database and hands over.
/// </summary>
public sealed class SpectatorHub(UserConnections connections, SpectatorRegistry registry, Db db)
    : StatefulUserHub<ISpectatorClient>(connections), ISpectatorServer
{
    public const string PATH = RealtimeAuth.PathPrefix + "/spectator";

    public const string FOREIGN_TOKEN_MESSAGE = "That score token is not yours.";

    public async Task BeginPlaySessionV2(long? scoreToken, SpectatorState state)
    {
        // A token names a play the server will store, so only its owner may stream under it. The
        // game's server refuses the same way; the client then plays on without streaming.
        if (scoreToken is long token)
        {
            await using var conn = await db.OpenAsync(Context.ConnectionAborted);
            long? owner = await conn.ExecuteScalarAsync<long?>("SELECT user_id FROM score_tokens WHERE id = @token", new { token });

            if (owner != UserId)
                throw new HubException(FOREIGN_TOKEN_MESSAGE);
        }

        await registry.BeginPlayAsync(Context.ConnectionId, scoreToken, state);
    }

    public Task SendFrameDataV2(long? scoreToken, FrameDataBundle data)
        => registry.SendFramesAsync(Context.ConnectionId, scoreToken, data);

    public Task EndPlaySessionV2(long? scoreToken, SpectatedUserState finalState)
        => registry.EndPlayAsync(Context.ConnectionId, scoreToken, finalState);

    public Task StartWatchingUser(int userId)
        => registry.StartWatchingAsync(Context.ConnectionId, Context.GetUsername(), userId);

    public Task EndWatchingUser(int userId)
        => registry.EndWatchingAsync(Context.ConnectionId, userId);

    protected override Task OnUserConnectedAsync(int userId, string connectionId)
    {
        registry.Connected(userId, connectionId);
        return Task.CompletedTask;
    }

    protected override Task CleanUpConnectionAsync(int userId, string connectionId)
        => registry.DisconnectedAsync(connectionId);
}
