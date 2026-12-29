using Dapper;
using Typebeat.Web.Data;

namespace Typebeat.Web.Chat;

/// <summary>
/// osu!'s timed silences (<c>chat_silences</c>, 106_global_chat.sql): a player is silenced while a row of
/// theirs has not ended. This server only honours them: a silenced player cannot post in any channel or
/// private conversation, and <c>chat/ack</c> names the silences that began since the client last asked,
/// so the game takes the silenced player's messages off its screen. Rows are written elsewhere.
/// </summary>
public sealed class ChatSilences(Db db)
{
    /// <summary>What a silenced player is told when they try to post.</summary>
    public const string SILENCED_MESSAGE = "You've been muted for a while. Try again later.";

    /// <summary>How many silences one ack names at most, as osu-web.</summary>
    public const int MAX_ACK_SILENCES = 100;

    /// <summary>Whether the player is silenced now.</summary>
    public async Task<bool> IsSilencedAsync(long userId)
    {
        await using var conn = await db.OpenAsync();

        return await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM chat_silences WHERE user_id = @userId AND ends_at > now())",
            new { userId });
    }

    /// <summary>
    /// <c>chat/ack</c>'s <c>silences</c>, as osu-web picks them: with <paramref name="historySince"/>, those after
    /// that silence; otherwise, with <paramref name="sinceMessageId"/>, those that began after that message was
    /// sent; with neither, none. Oldest first, at most <see cref="MAX_ACK_SILENCES"/>.
    /// </summary>
    public async Task<List<SilenceWire>> SinceAsync(long? sinceMessageId, long? historySince)
    {
        if (historySince == null && sinceMessageId == null)
            return new List<SilenceWire>();

        await using var conn = await db.OpenAsync();

        string sql = historySince != null
            ? "SELECT id, user_id AS userId FROM chat_silences WHERE id > @historySince ORDER BY id LIMIT @limit"
            : """
              SELECT s.id, s.user_id AS userId FROM chat_silences s
              WHERE s.created_at > (SELECT m.created_at FROM chat_messages m WHERE m.id = @sinceMessageId)
              ORDER BY s.id LIMIT @limit
              """;

        return (await conn.QueryAsync<SilenceWire>(sql, new { historySince, sinceMessageId, limit = MAX_ACK_SILENCES })).ToList();
    }

    /// <summary>The game's <c>ChatSilence</c>.</summary>
    public sealed class SilenceWire
    {
        [Newtonsoft.Json.JsonProperty("id")]
        public int Id { get; set; }

        [Newtonsoft.Json.JsonProperty("user_id")]
        public long UserId { get; set; }
    }
}
