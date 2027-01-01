using System.Collections.Concurrent;
using System.Globalization;
using Dapper;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Realtime;
using Typebeat.Web.Social;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Chat;

/// <summary>
/// Public channels and private conversations, modelled on osu-web's (room channels are
/// <see cref="RoomChat"/>'s). Everything is stored, so both survive a restart: the channels and their
/// messages (<c>chat_channels</c>, <c>chat_messages</c>), and who is in each with the last message they have
/// read (<c>chat_channel_users</c>, 107_global_chat.sql), which is how a second device or the next sign-in
/// knows what is unread.
///
/// <list type="bullet">
/// <item><b>Public channels</b> are made by the migrations. Any signed-in player reads them and joins or
/// leaves them; a member posts, and the message reaches every member on the notifications socket
/// (<c>chat.message.new</c>), the sender included.</item>
/// <item><b>Private conversations</b> are one channel per pair of players, made when one of them opens it
/// (<c>POST chat/channels</c>) or sends the first message (<c>POST chat/new</c>), and named for each player
/// after the other, as osu-web names them. Closing one hides it for that player only, until a message in it
/// arrives: then it opens for them again (<c>chat.channel.join</c>) before the message. Only the two read it.</item>
/// <item><b>Who may write to whom.</b> Nobody writes to themself; nobody writes to a player they have blocked,
/// or who has blocked them (<see cref="Blocks"/>); a player who takes private messages from followed players
/// only (<c>users.pm_friends_only</c>) takes them from the players they follow. All three are checked again on
/// every message, as osu-web checks them.</item>
/// <item><b>Every post</b>, public or private, is refused to a restricted or silenced player
/// (<see cref="ChatSilences"/>), and is held to room chat's length and to the send budget room chat keeps,
/// one budget across every channel (<see cref="RoomChat.SendLimiter"/>). The endpoint asks for a linked
/// Discord account first, as for a room message.</item>
/// <item><b>Discord.</b> The public channels are shared with channels of a Discord server
/// (<see cref="DiscordChat"/>).</item>
/// </list>
/// </summary>
public sealed class GlobalChat(Db db, NotificationSockets sockets, RoomChat rooms, IUserRestrictions restrictions, ChatSilences silences)
{
    /// <summary>A private message to oneself, to a player one has blocked, or to one who has blocked one.</summary>
    public const string CANNOT_MESSAGE_MESSAGE = "You can't message this player.";

    /// <summary>A private message to a player who takes them from players they follow only, and does not follow the sender.</summary>
    public const string FRIENDS_ONLY_MESSAGE = "This player only accepts messages from players they follow.";

    /// <summary>A conversation opened with a player who is not there: the words the friends and profile routes answer with.</summary>
    public const string USER_NOT_FOUND_MESSAGE = "user not found";

    /// <summary>The kind of each channel asked about (it never changes), so a request is routed without a query.</summary>
    private readonly ConcurrentDictionary<int, string> kinds = new ConcurrentDictionary<int, string>();

    /// <summary>Whether the channel is a public one or a private conversation, which this service serves.</summary>
    public async Task<bool> ServesAsync(long channelId)
        => await kindOfAsync(channelId) is ChatChannelWire.PUBLIC or ChatChannelWire.PM;

    // ---------------------------------------------------------------------------------------------
    // Listing.
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>GET chat/channels</c>: every public channel, as the player sees it.</summary>
    public async Task<List<ChatChannelWire>> PublicChannelsAsync(long userId)
    {
        await using var conn = await db.OpenAsync();
        return (await rowsAsync(conn, userId, "c.type = 'PUBLIC'", null)).Select(wireOf).ToList();
    }

    /// <summary><c>chat/updates</c> presence: the public channels the player is in and their open conversations.</summary>
    public async Task<List<ChatChannelWire>> PresenceOf(long userId)
    {
        await using var conn = await db.OpenAsync();
        return (await rowsAsync(conn, userId, "cu.user_id IS NOT NULL AND NOT cu.hidden", null)).Select(wireOf).ToList();
    }

    // ---------------------------------------------------------------------------------------------
    // One channel.
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>PUT chat/channels/{id}/users/{user}</c>: into a public channel, or a conversation of one's own opened again.</summary>
    public async Task<ChatChannelWire> JoinChannelAsync(long userId, long channelId)
    {
        await using var conn = await db.OpenAsync();
        var channel = await channelAsync(conn, userId, channelId);
        bool changed;

        if (channel.Type == ChatChannelWire.PUBLIC)
        {
            changed = await conn.ExecuteAsync(
                "INSERT INTO chat_channel_users (channel_id, user_id) VALUES (@channelId, @userId) ON CONFLICT DO NOTHING",
                new { channelId = channel.Id, userId }) > 0;
        }
        else
        {
            if (!channel.HasPlayer(userId))
                throw new ChatRefusedException(StatusCodes.Status403Forbidden, RoomChat.NO_ACCESS_MESSAGE);

            changed = await showAsync(conn, channel.Id, userId);
        }

        var wire = wireOf(await channelAsync(conn, userId, channelId));

        if (changed)
            sockets.Push(userId, "chat.channel.join", wire);

        return wire;
    }

    /// <summary>
    /// <c>DELETE chat/channels/{id}/users/{user}</c>: out of a public channel, or a conversation closed until
    /// its next message. Leaving one not joined changes nothing and is not an error, as for a room's channel.
    /// </summary>
    public async Task PartChannelAsync(long userId, long channelId)
    {
        await using var conn = await db.OpenAsync();
        var channel = await channelAsync(conn, userId, channelId);

        int changed = channel.Type == ChatChannelWire.PUBLIC
            ? await conn.ExecuteAsync("DELETE FROM chat_channel_users WHERE channel_id = @channelId AND user_id = @userId", new { channelId = channel.Id, userId })
            : await conn.ExecuteAsync("UPDATE chat_channel_users SET hidden = true WHERE channel_id = @channelId AND user_id = @userId AND NOT hidden", new { channelId = channel.Id, userId });

        if (changed > 0)
            sockets.Push(userId, "chat.channel.part", wireOf(await channelAsync(conn, userId, channelId)));
    }

    /// <summary><c>GET chat/channels/{id}</c>: the channel and, for a conversation, its two players.</summary>
    public async Task<(ChatChannelWire Channel, long[] Users)> GetChannelAsync(long userId, long channelId)
    {
        await using var conn = await db.OpenAsync();
        var channel = await readableAsync(conn, userId, channelId);
        return (wireOf(channel), channel.Players);
    }

    /// <summary><c>PUT chat/channels/{id}/mark-as-read/{message}</c>, for a member: never past the last message, never backwards.</summary>
    public async Task MarkAsReadAsync(long userId, long channelId, long messageId)
    {
        await using var conn = await db.OpenAsync();
        var channel = await channelAsync(conn, userId, channelId);

        if (!channel.Member)
            throw new ChatRefusedException(StatusCodes.Status404NotFound, RoomChat.NOT_FOUND_MESSAGE);

        long read = Math.Min(messageId, channel.LastMessageId ?? 0);

        if (read > 0)
        {
            await conn.ExecuteAsync(
                """
                UPDATE chat_channel_users SET last_read_id = @read
                WHERE channel_id = @channelId AND user_id = @userId AND (last_read_id IS NULL OR last_read_id < @read)
                """,
                new { channelId = channel.Id, userId, read });
        }
    }

    /// <summary><c>GET chat/channels/{id}/messages</c>: osu-web's paging (<see cref="RoomChat.PageAsync"/>).</summary>
    public async Task<List<ChatMessageWire>> MessagesAsync(long userId, long channelId, int? limit, long? since, long? until, string urlBase)
    {
        await using var conn = await db.OpenAsync();
        var channel = await readableAsync(conn, userId, channelId);
        return await RoomChat.PageAsync(conn, channel.Id, limit, since, until, urlBase);
    }

    // ---------------------------------------------------------------------------------------------
    // Writing.
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>POST chat/channels/{id}/messages</c>: a member's message, stored and sent to every member.</summary>
    public async Task<ChatMessageWire> SendAsync(AuthedUser sender, long channelId, string? content, bool isAction, string? uuid, string urlBase)
    {
        await using var conn = await db.OpenAsync();
        var channel = await channelAsync(conn, sender.Id, channelId);

        bool allowed = channel.Type == ChatChannelWire.PUBLIC ? channel.Member : channel.HasPlayer(sender.Id);

        if (!allowed)
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, RoomChat.NO_ACCESS_MESSAGE);

        await ensureMaySendAsync(sender);

        if (channel.Type == ChatChannelWire.PM)
            await ensureMayMessageAsync(conn, sender.Id, channel.OtherOf(sender.Id), existing: true);

        string text = checkedText(content);
        ensureBudget(sender);

        return await storeAsync(conn, sender, channel, text, isAction, uuid, urlBase, alwaysJoinSender: false);
    }

    /// <summary>
    /// <c>POST chat/channels</c> with <c>type=PM</c>: the conversation with <paramref name="targetId"/>, made if
    /// there is none, open for the caller, with its newest messages. The other player sees it once a message
    /// is sent in it.
    /// </summary>
    public async Task<(ChatChannelWire Channel, List<ChatMessageWire> RecentMessages)> OpenConversationAsync(AuthedUser user, long targetId, string urlBase)
    {
        await using var conn = await db.OpenAsync();

        await ensureMaySendAsync(user);
        await ensureMayMessageAsync(conn, user.Id, targetId, existing: false);

        int channelId = await conversationAsync(conn, user.Id, targetId);
        await showAsync(conn, channelId, user.Id);

        // Announced to the caller's every client, the one that asked included, as a join of the conversation.
        var wire = wireOf(await channelAsync(conn, user.Id, channelId));
        sockets.Push(user.Id, "chat.channel.join", wire);

        return (wire, await RoomChat.PageAsync(conn, channelId, null, null, null, urlBase));
    }

    /// <summary>
    /// <c>POST chat/new</c>: the first message of a conversation the client has no channel for yet. The
    /// conversation is made if there is none and opens for both players, the sender's client learning its id
    /// from <c>chat.channel.join</c>, before the message arrives on the socket.
    /// </summary>
    public async Task<(ChatChannelWire Channel, ChatMessageWire Message)> SendNewAsync(AuthedUser sender, long targetId, string? content, bool isAction, string? uuid, string urlBase)
    {
        await using var conn = await db.OpenAsync();

        await ensureMaySendAsync(sender);
        await ensureMayMessageAsync(conn, sender.Id, targetId, existing: false);

        string text = checkedText(content);
        ensureBudget(sender);

        int channelId = await conversationAsync(conn, sender.Id, targetId);
        var channel = await channelAsync(conn, sender.Id, channelId);
        var message = await storeAsync(conn, sender, channel, text, isAction, uuid, urlBase, alwaysJoinSender: true);

        return (wireOf(await channelAsync(conn, sender.Id, channelId)), message);
    }

    // ---------------------------------------------------------------------------------------------
    // Rules.
    // ---------------------------------------------------------------------------------------------

    /// <summary>A post from a restricted or silenced player is refused, wherever it goes.</summary>
    private async Task ensureMaySendAsync(AuthedUser sender)
    {
        if (await restrictions.IsRestrictedAsync((int)sender.Id))
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, RoomChat.RESTRICTED_MESSAGE);

        if (await silences.IsSilencedAsync(sender.Id))
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, ChatSilences.SILENCED_MESSAGE);
    }

    /// <summary>
    /// Whether <paramref name="senderId"/> may write to <paramref name="targetId"/> privately: never to oneself,
    /// never across a block either way, and to a player taking messages from followed players only, only if they
    /// follow the sender. A player who is not there (no account, a deleted or a restricted one) is not found when
    /// a conversation is started, and cannot be written to in one that exists.
    /// </summary>
    private static async Task ensureMayMessageAsync(NpgsqlConnection conn, long senderId, long targetId, bool existing)
    {
        if (senderId == targetId)
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, CANNOT_MESSAGE_MESSAGE);

        var target = await conn.QuerySingleOrDefaultAsync<TargetRow>(
            """
            SELECT u.pm_friends_only AS FriendsOnly,
                   EXISTS (SELECT 1 FROM user_follows f WHERE f.follower_id = u.id AND f.followee_id = @senderId AND f.kind = 'user') AS FollowsSender
            FROM users u
            WHERE u.id = @targetId AND NOT u.restricted AND u.deleted_at IS NULL
            """,
            new { senderId, targetId });

        if (target == null)
        {
            throw existing
                ? new ChatRefusedException(StatusCodes.Status403Forbidden, CANNOT_MESSAGE_MESSAGE)
                : new ChatRefusedException(StatusCodes.Status404NotFound, USER_NOT_FOUND_MESSAGE);
        }

        if (await Blocks.BetweenAsync(conn, senderId, targetId))
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, CANNOT_MESSAGE_MESSAGE);

        if (target.FriendsOnly && !target.FollowsSender)
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, FRIENDS_ONLY_MESSAGE);
    }

    /// <summary>The text as stored, or the refusal for a blank or overlong one (room chat's rules and words).</summary>
    private static string checkedText(string? content)
    {
        string text = RoomChat.Normalise(content);

        if (text.Length == 0)
            throw new ChatRefusedException(StatusCodes.Status422UnprocessableEntity, RoomChat.EMPTY_MESSAGE);

        if (RoomChat.LengthOf(text) > RoomChat.MESSAGE_LENGTH_LIMIT)
            throw new ChatRefusedException(StatusCodes.Status422UnprocessableEntity, RoomChat.TOO_LONG_MESSAGE);

        return text;
    }

    private void ensureBudget(AuthedUser sender)
    {
        if (!rooms.SendLimiter.Allow(sender.Id.ToString(CultureInfo.InvariantCulture)))
            throw new ChatRefusedException(StatusCodes.Status429TooManyRequests, RoomChat.RATE_LIMITED_MESSAGE);
    }

    // ---------------------------------------------------------------------------------------------
    // Storage and delivery.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Stores the message and delivers it: a conversation opens again for a player who had closed it (and, with
    /// <paramref name="alwaysJoinSender"/>, is announced to the sender either way), then every member receives
    /// the message, the sender included, who has read it.
    /// </summary>
    private async Task<ChatMessageWire> storeAsync(NpgsqlConnection conn, AuthedUser sender, ChannelRow channel, string text, bool isAction, string? uuid, string urlBase, bool alwaysJoinSender)
    {
        var stored = await conn.QuerySingleAsync<(long id, DateTime createdAt)>(
            """
            INSERT INTO chat_messages (channel_id, user_id, content, is_action)
            VALUES (@channelId, @userId, @text, @isAction)
            RETURNING id, created_at
            """,
            new { channelId = channel.Id, userId = sender.Id, text, isAction });

        long[] recipients;
        var joined = new List<long>();

        if (channel.Type == ChatChannelWire.PM)
        {
            joined.AddRange(await conn.QueryAsync<long>(
                "UPDATE chat_channel_users SET hidden = false WHERE channel_id = @channelId AND hidden RETURNING user_id",
                new { channelId = channel.Id }));

            if (alwaysJoinSender && !joined.Contains(sender.Id))
                joined.Add(sender.Id);

            recipients = channel.Players;
        }
        else
        {
            recipients = (await conn.QueryAsync<long>(
                "SELECT user_id FROM chat_channel_users WHERE channel_id = @channelId", new { channelId = channel.Id })).ToArray();
        }

        // The sender has read their own message, as osu-web marks it.
        await conn.ExecuteAsync(
            "UPDATE chat_channel_users SET last_read_id = @id WHERE channel_id = @channelId AND user_id = @userId AND (last_read_id IS NULL OR last_read_id < @id)",
            new { channelId = channel.Id, userId = sender.Id, id = stored.id });

        foreach (long user in joined)
            sockets.Push(user, "chat.channel.join", wireOf(await channelAsync(conn, user, channel.Id)));

        string? relayed = string.IsNullOrEmpty(uuid) || uuid.Length > max_uuid_length ? null : uuid;
        var senderWire = UserWire.Compact(urlBase, sender.Id, sender.Username, sender.CountryCode, sender.AvatarKey);

        var message = new ChatMessageWire
        {
            ChannelId = channel.Id,
            Content = text,
            IsAction = isAction,
            MessageId = stored.id,
            SenderId = sender.Id,
            Timestamp = new DateTimeOffset(DateTime.SpecifyKind(stored.createdAt, DateTimeKind.Utc)),
            Uuid = relayed,
        };

        var payload = new { messages = new[] { message }, users = new[] { senderWire } };

        foreach (long recipient in recipients)
            sockets.Push(recipient, "chat.message.new", payload);

        return new ChatMessageWire
        {
            ChannelId = message.ChannelId,
            Content = message.Content,
            IsAction = message.IsAction,
            MessageId = message.MessageId,
            SenderId = message.SenderId,
            Timestamp = message.Timestamp,
            Uuid = message.Uuid,
            Sender = senderWire,
        };
    }

    /// <summary>
    /// The conversation of the two players, made if there is none: osu-web's <c>#pm_{low}-{high}</c>, with a row
    /// for each player. A new one is closed for <paramref name="targetId"/> until its first message.
    /// </summary>
    private static async Task<int> conversationAsync(NpgsqlConnection conn, long userId, long targetId)
    {
        long low = Math.Min(userId, targetId), high = Math.Max(userId, targetId);

        int? id = await conn.ExecuteScalarAsync<int?>(
            """
            INSERT INTO chat_channels (type, name, pm_low_id, pm_high_id)
            VALUES ('PM', @name, @low, @high)
            ON CONFLICT (pm_low_id, pm_high_id) WHERE type = 'PM' DO NOTHING
            RETURNING id
            """,
            new { name = $"#pm_{low}-{high}", low, high });

        id ??= await conn.ExecuteScalarAsync<int>(
            "SELECT id FROM chat_channels WHERE type = 'PM' AND pm_low_id = @low AND pm_high_id = @high", new { low, high });

        await conn.ExecuteAsync(
            """
            INSERT INTO chat_channel_users (channel_id, user_id, hidden)
            VALUES (@id, @userId, false), (@id, @targetId, true)
            ON CONFLICT DO NOTHING
            """,
            new { id, userId, targetId });

        return id.Value;
    }

    /// <summary>Opens the conversation for the player again; whether it was closed.</summary>
    private static async Task<bool> showAsync(NpgsqlConnection conn, int channelId, long userId)
        => await conn.ExecuteAsync(
            """
            INSERT INTO chat_channel_users (channel_id, user_id, hidden) VALUES (@channelId, @userId, false)
            ON CONFLICT (channel_id, user_id) DO UPDATE SET hidden = false WHERE chat_channel_users.hidden
            """,
            new { channelId, userId }) > 0;

    // ---------------------------------------------------------------------------------------------
    // Reading the rows.
    // ---------------------------------------------------------------------------------------------

    private async Task<string?> kindOfAsync(long channelId)
    {
        if (channelId <= 0 || channelId > int.MaxValue)
            return null;

        if (kinds.TryGetValue((int)channelId, out string? known))
            return known;

        await using var conn = await db.OpenAsync();
        string? kind = await conn.ExecuteScalarAsync<string?>("SELECT type FROM chat_channels WHERE id = @id", new { id = (int)channelId });

        if (kind != null)
            kinds[(int)channelId] = kind;

        return kind;
    }

    /// <summary>The public channel or conversation as <paramref name="userId"/> stands to it, or the refusal for one that does not exist.</summary>
    private static async Task<ChannelRow> channelAsync(NpgsqlConnection conn, long userId, long channelId)
    {
        var row = channelId is > 0 and <= int.MaxValue
            ? (await rowsAsync(conn, userId, "c.id = @channelId", (int)channelId)).SingleOrDefault()
            : null;

        return row ?? throw new ChatRefusedException(StatusCodes.Status404NotFound, RoomChat.NOT_FOUND_MESSAGE);
    }

    /// <summary>A public channel is read by anyone; a conversation by its two players, and to anyone else it does not exist, as osu-web.</summary>
    private static async Task<ChannelRow> readableAsync(NpgsqlConnection conn, long userId, long channelId)
    {
        var channel = await channelAsync(conn, userId, channelId);

        if (channel.Type == ChatChannelWire.PM && !channel.HasPlayer(userId))
            throw new ChatRefusedException(StatusCodes.Status404NotFound, RoomChat.NOT_FOUND_MESSAGE);

        return channel;
    }

    private static async Task<List<ChannelRow>> rowsAsync(NpgsqlConnection conn, long userId, string where, int? channelId)
        => (await conn.QueryAsync<ChannelRow>(
            $"""
             SELECT c.id AS Id, c.type AS Type, c.name AS Name, c.description AS Description,
                    c.pm_low_id AS PmLowId, c.pm_high_id AS PmHighId,
                    (cu.user_id IS NOT NULL) AS Member, cu.last_read_id AS LastReadId,
                    (SELECT max(m.id) FROM chat_messages m WHERE m.channel_id = c.id AND m.hidden_at IS NULL) AS LastMessageId,
                    other.username::text AS OtherName
             FROM chat_channels c
             LEFT JOIN chat_channel_users cu ON cu.channel_id = c.id AND cu.user_id = @userId
             LEFT JOIN users other ON c.type = 'PM'
                                  AND other.id = CASE WHEN c.pm_low_id = @userId THEN c.pm_high_id ELSE c.pm_low_id END
             WHERE c.type IN ('PUBLIC', 'PM') AND {where}
             ORDER BY c.id
             """,
            new { userId, channelId })).ToList();

    /// <summary>
    /// The channel as its row's player sees it: a conversation is named after the other player, as osu-web
    /// names it for each, and lists both players.
    /// </summary>
    private static ChatChannelWire wireOf(ChannelRow channel)
    {
        bool pm = channel.Type == ChatChannelWire.PM;

        return new ChatChannelWire
        {
            ChannelId = channel.Id,
            Description = pm ? string.Empty : channel.Description,
            MessageLengthLimit = RoomChat.MESSAGE_LENGTH_LIMIT,
            Name = pm ? channel.OtherName ?? channel.Name : channel.Name,
            Type = channel.Type,
            CurrentUserAttributes = new ChatChannelUserAttributesWire
            {
                CanMessage = channel.Member,
                CanMessageError = channel.Member ? null : RoomChat.NO_ACCESS_MESSAGE,
                LastReadId = channel.LastReadId,
            },
            LastReadId = channel.LastReadId,
            LastMessageId = channel.LastMessageId,
            Users = channel.Players,
        };
    }

    /// <summary>The longest client deduplication key relayed back, as room chat.</summary>
    private const int max_uuid_length = 64;

    private sealed class TargetRow
    {
        public bool FriendsOnly { get; set; }
        public bool FollowsSender { get; set; }
    }

    private sealed class ChannelRow
    {
        public int Id { get; set; }
        public string Type { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public long? PmLowId { get; set; }
        public long? PmHighId { get; set; }
        public bool Member { get; set; }
        public long? LastReadId { get; set; }
        public long? LastMessageId { get; set; }
        public string? OtherName { get; set; }

        /// <summary>A conversation's two players, lower id first; nobody for a public channel.</summary>
        public long[] Players => PmLowId is long low && PmHighId is long high ? [low, high] : [];

        public bool HasPlayer(long userId) => PmLowId == userId || PmHighId == userId;

        public long OtherOf(long userId) => PmLowId == userId ? PmHighId!.Value : PmLowId!.Value;
    }
}
