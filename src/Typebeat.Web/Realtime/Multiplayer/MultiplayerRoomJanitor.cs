using Dapper;
using Typebeat.Web.Data;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// At start, closes every room a previous run left open. A live room is memory, so a restart takes
/// every room with it; their rows would otherwise read as open forever (on <c>GET rooms/{id}</c>, and
/// to the room score token, which takes no score for a room that has ended). Runs once, after the
/// migrations (which finish before the app starts its hosted services), and never fails the start.
/// </summary>
public sealed class MultiplayerRoomJanitor(Db db, ILogger<MultiplayerRoomJanitor> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = await db.OpenAsync(cancellationToken);
            int closed = await conn.ExecuteAsync("UPDATE multiplayer_rooms SET ends_at = now(), status = 'idle', participant_count = 0 WHERE ends_at IS NULL");

            if (closed > 0)
                logger.LogInformation("Closed {Count} multiplayer room(s) left open by the previous run.", closed);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not close the multiplayer rooms left open by the previous run.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
