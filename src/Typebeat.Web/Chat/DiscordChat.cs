using System.Text;
using Dapper;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Chat;

/// <summary>
/// The public channels (<see cref="GlobalChat"/>) shared with channels of a Discord server. A bot carries the messages
/// both ways over <see cref="Endpoints.DiscordChatEndpoints"/>:
///
/// <list type="bullet">
/// <item><b>To Discord</b>, it reads the messages players have sent since the last one it read
/// (<see cref="SentInGameAsync"/>), never the ones that came from Discord.</item>
/// <item><b>From Discord</b>, it hands over each message (<see cref="StoreAsync"/>), which is stored in the channel and
/// reaches every member like a player's. Its sender is no account: the game reads user 0, its own id for a sender
/// without a profile, under the writer's Discord name with <see cref="MARK"/> after it. The mark holds characters no
/// username can, so nobody in Discord passes for a player.</item>
/// <item>A message deleted in Discord leaves the channel's history (<see cref="RemoveAsync"/>).</item>
/// </list>
/// </summary>
public sealed class DiscordChat(Db db, NotificationSockets sockets)
{
    /// <summary>Follows the name of everybody who writes from Discord.</summary>
    public const string MARK = " (Discord)";

    /// <summary>
    /// The widest name kept before the mark, in the widths <see cref="columnsOf"/> counts: what the game's column of
    /// names fits beside the mark. A wider one is cut and ends in an ellipsis.
    /// </summary>
    public const int MAX_NAME_COLUMNS = 12;

    /// <summary>The sender's id as the game reads it (its <c>APIUser.SYSTEM_USER_ID</c>).</summary>
    public const long SENDER_ID = 0;

    public const int DEFAULT_LIMIT = 50;
    public const int MAX_LIMIT = 200;

    private const string ellipsis = "\u2026";

    // ---------------------------------------------------------------------------------------------
    // To Discord.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The messages players sent in the public channels after <paramref name="afterId"/>, oldest first. One is served
    /// once it is a second old: ids are given out before the rows can be seen, and by then every lower one can be.
    /// </summary>
    public async Task<List<SentMessage>> SentInGameAsync(long afterId, int limit, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        return (await conn.QueryAsync<SentMessage>(new CommandDefinition(
            """
            SELECT m.id AS Id, c.name AS Channel, m.user_id AS UserId, u.username::text AS Username, u.avatar_key AS AvatarKey,
                   m.content AS Content, m.is_action AS IsAction, m.created_at AS CreatedAt
            FROM chat_messages m
            JOIN chat_channels c ON c.id = m.channel_id
            JOIN users u ON u.id = m.user_id
            WHERE m.id > @afterId AND c.type = 'PUBLIC' AND m.hidden_at IS NULL AND m.created_at < now() - interval '1 second'
            ORDER BY m.id
            LIMIT @limit
            """,
            new { afterId, limit = Math.Clamp(limit, 1, MAX_LIMIT) }, cancellationToken: ct))).ToList();
    }

    // ---------------------------------------------------------------------------------------------
    // From Discord.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Stores a message written in Discord in the public channel <paramref name="channelName"/> and sends it to every
    /// member. Returns its id; the same one, and nothing sent, for a message stored before. Refused for a channel that
    /// is not there and for a blank text; a text over the channel's length is cut.
    /// </summary>
    public async Task<long> StoreAsync(string? channelName, long discordMessageId, string? name, string? username, string? content, string urlBase, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        int? channelId = await conn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT id FROM chat_channels WHERE type = 'PUBLIC' AND name = @channelName", new { channelName }, cancellationToken: ct));

        if (channelId == null)
            throw new ChatRefusedException(StatusCodes.Status404NotFound, RoomChat.NOT_FOUND_MESSAGE);

        string text = cut(RoomChat.Normalise(content), RoomChat.MESSAGE_LENGTH_LIMIT);

        if (text.Length == 0)
            throw new ChatRefusedException(StatusCodes.Status422UnprocessableEntity, RoomChat.EMPTY_MESSAGE);

        string shown = NameOf(name, username);

        var stored = await conn.QuerySingleOrDefaultAsync<(long Id, DateTime CreatedAt)?>(new CommandDefinition(
            """
            INSERT INTO chat_messages (channel_id, discord_message_id, discord_name, content)
            VALUES (@channelId, @discordMessageId, @shown, @text)
            ON CONFLICT (discord_message_id) WHERE discord_message_id IS NOT NULL DO NOTHING
            RETURNING id, created_at
            """,
            new { channelId, discordMessageId, shown, text }, cancellationToken: ct));

        if (stored is not { } message)
        {
            return await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT id FROM chat_messages WHERE discord_message_id = @discordMessageId", new { discordMessageId }, cancellationToken: ct));
        }

        var payload = new
        {
            messages = new[]
            {
                new ChatMessageWire
                {
                    ChannelId = channelId.Value,
                    Content = text,
                    MessageId = message.Id,
                    SenderId = SENDER_ID,
                    Timestamp = new DateTimeOffset(DateTime.SpecifyKind(message.CreatedAt, DateTimeKind.Utc)),
                },
            },
            users = new[] { UserWire.Compact(urlBase, SENDER_ID, shown, Countries.Unknown, null) },
        };

        foreach (long member in await conn.QueryAsync<long>(new CommandDefinition(
                     "SELECT user_id FROM chat_channel_users WHERE channel_id = @channelId", new { channelId }, cancellationToken: ct)))
            sockets.Push(member, "chat.message.new", payload);

        return message.Id;
    }

    /// <summary>Takes a message deleted in Discord out of its channel's history. Nothing happens for one that never was here.</summary>
    public async Task RemoveAsync(long discordMessageId, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE chat_messages SET hidden_at = now() WHERE discord_message_id = @discordMessageId AND hidden_at IS NULL",
            new { discordMessageId }, cancellationToken: ct));
    }

    // ---------------------------------------------------------------------------------------------
    // Moderation.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes a player's message out of its channel and silences them in chat and danmu (<c>chat_silences</c>) for
    /// <paramref name="silence"/> from now, in one transaction, answering when the silence ends. A message already taken
    /// out, or one from Discord, is left as it is and silences nobody, so asking twice silences once.
    /// </summary>
    public async Task<(Danmu.CheckOutcome Outcome, DateTime? SilencedUntil)> RefuseAsync(long messageId, TimeSpan silence, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        long? senderId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
            "UPDATE chat_messages SET hidden_at = now() WHERE id = @messageId AND hidden_at IS NULL AND user_id IS NOT NULL RETURNING user_id",
            new { messageId }, tx, cancellationToken: ct));

        if (senderId is not { } sender)
        {
            bool exists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM chat_messages WHERE id = @messageId)", new { messageId }, tx, cancellationToken: ct));

            return (exists ? Danmu.CheckOutcome.NotHeld : Danmu.CheckOutcome.Missing, null);
        }

        DateTime endsAt = await conn.ExecuteScalarAsync<DateTime>(new CommandDefinition(
            "INSERT INTO chat_silences (user_id, ends_at) VALUES (@sender, now() + @silence) RETURNING ends_at",
            new { sender, silence }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (Danmu.CheckOutcome.Done, endsAt);
    }

    // ---------------------------------------------------------------------------------------------
    // Text.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The name a Discord writer is shown under: what the game can draw of their display name, else of their username
    /// (plain Latin letters on Discord), with runs of spaces closed up, cut to <see cref="MAX_NAME_COLUMNS"/>, then the
    /// mark.
    /// </summary>
    public static string NameOf(string? displayName, string? username)
    {
        string name = drawable(displayName);

        if (name.Length == 0)
            name = drawable(username);

        int columns = 0;

        for (int i = 0; i < name.Length; i++)
        {
            columns += columnsOf(name[i]);

            if (columns > MAX_NAME_COLUMNS)
            {
                // Back to where the ellipsis fits too.
                while (columns > MAX_NAME_COLUMNS - 1)
                    columns -= columnsOf(name[i--]);

                name = name[..(i + 1)].TrimEnd() + ellipsis;
                break;
            }
        }

        return (name + MARK).TrimStart();
    }

    private static string drawable(string? name)
    {
        var builder = new StringBuilder();

        foreach (char c in RoomChat.Normalise(name))
        {
            bool space = char.IsWhiteSpace(c);

            if (space ? builder.Length > 0 && builder[^1] != ' ' : DanmuText.IsDrawable(c))
                builder.Append(space ? ' ' : c);
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>How wide a character is drawn beside a Latin letter: two for the square ones of Chinese, Japanese and Korean.</summary>
    private static int columnsOf(char c) => c is >= '\u1100' and <= '\u11FF' or >= '\u2E80' and <= '\uD7FB' or >= '\uF900' and <= '\uFAFF' or >= '\uFE30' and <= '\uFF60' ? 2 : 1;

    private static string cut(string text, int length)
        => RoomChat.LengthOf(text) <= length
            ? text
            : string.Concat(text.EnumerateRunes().Take(length - 1)).TrimEnd() + ellipsis;

    // ---------------------------------------------------------------------------------------------
    // Wire.
    // ---------------------------------------------------------------------------------------------

    /// <summary>One message sent in the game, as the bot reads it.</summary>
    public sealed class SentMessage
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        /// <summary>The channel's name in the game, <c>#lobby</c>.</summary>
        [JsonProperty("channel")]
        public string Channel { get; set; } = string.Empty;

        [JsonProperty("user_id")]
        public long UserId { get; set; }

        [JsonProperty("username")]
        public string Username { get; set; } = string.Empty;

        [JsonProperty("avatar_key")]
        public string? AvatarKey { get; set; }

        [JsonProperty("content")]
        public string Content { get; set; } = string.Empty;

        /// <summary>Whether it is a <c>/me</c> message.</summary>
        [JsonProperty("is_action")]
        public bool IsAction { get; set; }

        [JsonProperty("created_at")]
        public DateTime CreatedAt { get; set; }
    }
}
