namespace Typebeat.Web.Realtime.Spectator;

/// <summary>
/// The one door from score storage into the spectator hub: a submission calls
/// <see cref="ScoreStoredAsync"/> once its transaction has committed the score for a token, and the
/// player plus everyone watching them hear <c>UserScoreProcessed</c> (the game's server sends it once
/// its score processor has run; here the submission IS the processing, pp included). The solo submit
/// (Endpoints/ScoreEndpoints.cs) calls it; a room submit calls the same.
///
/// <para>Never throws: the score is already stored, and a realtime hiccup must not turn a stored
/// play into a failed submission on the player's screen.</para>
/// </summary>
public sealed class ScoreProcessedNotifier(SpectatorRegistry registry, ILogger<ScoreProcessedNotifier> logger)
{
    public async Task ScoreStoredAsync(long userId, long scoreToken, long scoreId)
    {
        try
        {
            await registry.ScoreProcessedAsync(checked((int)userId), scoreId);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "UserScoreProcessed for user {UserId}, token {Token}, score {ScoreId} was not delivered.", userId, scoreToken, scoreId);
        }
    }
}
