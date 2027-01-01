using System.Text;
using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Realtime;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Chat;

/// <summary>
/// What the multiplayer rooms tell the chat (<see cref="Realtime.Multiplayer.MultiplayerRooms"/>): a room
/// opened, a player came in, a player went out. Each call runs under the room's own gate, in the order
/// the room changed, so the channel's members are always the room's.
/// </summary>
public interface IRoomChat
{
    /// <summary>
    /// Opens the channel of a room that has just been made, with <paramref name="hostId"/> in it, and
    /// returns its id, the room payloads' <c>channel_id</c>. Throws when the channel cannot be stored,
    /// which fails the room's creation; once it returns, the channel is open.
    /// </summary>
    Task<int> OpenAsync(long roomId, string roomName, int hostId);

    /// <summary>A player joined the room, so joins its channel. Never throws.</summary>
    Task JoinedAsync(long roomId, int userId);

    /// <summary>
    /// A player left the room (by choice, kick or disconnect), so leaves its channel; with
    /// <paramref name="roomClosed"/> they were the last, and the channel closes. Never throws.
    /// </summary>
    Task LeftAsync(long roomId, int userId, bool roomClosed);
}

/// <summary>An <see cref="IRoomChat"/> that keeps no channel, for rooms run without chat (the room state machine's own tests).</summary>
public sealed class NoRoomChat : IRoomChat
{
    public static readonly NoRoomChat Instance = new NoRoomChat();

    public Task<int> OpenAsync(long roomId, string roomName, int hostId) => Task.FromResult(0);

    public Task JoinedAsync(long roomId, int userId) => Task.CompletedTask;

    public Task LeftAsync(long roomId, int userId, bool roomClosed) => Task.CompletedTask;
}

/// <summary>A chat request turned down: the status and the words the client is answered with.</summary>
public sealed class ChatRefusedException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Room chat: one channel per realtime multiplayer room (public channels and private messages are
/// <see cref="GlobalChat"/>'s). Modelled on osu-web's multiplayer channels: the room
/// opens it (<c>Channel::createMultiplayer</c>), joining and leaving the room joins and leaves it, and
/// a message goes through <c>Chat::sendMessage</c>'s checks and reaches every member, the sender
/// included, as <c>chat.message.new</c> on the notifications socket (<see cref="NotificationSockets"/>).
///
/// <list type="bullet">
/// <item><b>Who.</b> Only a player in the room reads or writes its channel. A player who parts the channel
/// (the client's <c>LeaveChannelRequest</c>) stays in the room and may join it again
/// (<c>JoinChannelRequest</c>); anyone else is refused.</item>
/// <item><b>Restricted.</b> A restricted account cannot send. Its bearer already authenticates nobody
/// (<see cref="AuthExtensions.ResolveBearerAsync"/>), so it never reaches the chat, and the chat reads the
/// restriction again as it sends (<see cref="IUserRestrictions"/>), for a player restricted while their
/// request was under way. A silenced player cannot send either (<see cref="ChatSilences"/>).</item>
/// <item><b>Length.</b> At most <see cref="MESSAGE_LENGTH_LIMIT"/> characters (Unicode code points, as
/// osu-web's <c>mb_strlen</c> counts) after trimming and folding line breaks to spaces, and never blank.</item>
/// <item><b>Rate.</b> At most <see cref="MESSAGES_PER_WINDOW"/> messages in <see cref="RATE_WINDOW"/> per
/// player, across every channel, in fixed windows from the player's first message (<see cref="FixedWindowLimiter"/>).
/// A refused attempt that got that far counts too, as osu-web counts attempts, so flooding keeps a player waiting.
/// The budget is shared with <see cref="GlobalChat"/>, so it holds across every channel and conversation.</item>
/// <item><b>Closed.</b> When the last player leaves, the channel closes with the room and takes nothing
/// more, not even a read: a request for it is told so, distinctly from a channel that never was (a part
/// is still answered, as a change of nothing).</item>
/// </list>
///
/// <para>Every message is stored (<c>chat_messages</c>, 065_room_chat.sql: sender, time, room and text) so
/// a report can be reviewed after the room is gone. Membership is memory, like the room it follows: a
/// restart ends every room, and <see cref="RoomChatJanitor"/> closes their channels' rows.</para>
/// </summary>
public sealed class RoomChat(Db db, NotificationSockets sockets, IUserRestrictions restrictions, ChatSilences silences, ILogger<RoomChat> logger) : IRoomChat
{
    /// <summary>osu-web's default <c>chat.message_length_limit</c>, served to the client as the channel's <c>message_length_limit</c>, which caps its text box.</summary>
    public const int MESSAGE_LENGTH_LIMIT = 450;

    /// <summary>
    /// A player's message budget per <see cref="RATE_WINDOW"/>. The same one message a second osu-web
    /// allows by default when kept up, but taken as a burst of five, because room chat comes in bursts
    /// ("ready?", "go", "gg") between long quiet stretches of play.
    /// </summary>
    public const int MESSAGES_PER_WINDOW = 5;

    public static readonly TimeSpan RATE_WINDOW = TimeSpan.FromSeconds(5);

    /// <summary>How many messages one history request returns at most, as osu-web.</summary>
    public const int MAX_HISTORY_LIMIT = 50;

    public const string NOT_FOUND_MESSAGE = "The channel does not exist";
    public const string NO_ACCESS_MESSAGE = "You do not have access to that channel";
    public const string RESTRICTED_MESSAGE = "You cannot send messages while silenced, restricted or banned";
    public const string CLOSED_MESSAGE = "This room has closed, and its chat with it";
    public const string EMPTY_MESSAGE = "Cannot send blank message";
    public const string TOO_LONG_MESSAGE = "The message you are trying to send is too long";
    public const string RATE_LIMITED_MESSAGE = "You are sending messages too quickly, please wait a bit before trying again";

    /// <summary>The longest client deduplication key relayed back; the game sends a 36 character GUID.</summary>
    private const int max_uuid_length = 64;

    /// <summary>The send budget; a test may hand in one on its own clock.</summary>
    public FixedWindowLimiter SendLimiter { get; init; } = new FixedWindowLimiter(MESSAGES_PER_WINDOW, RATE_WINDOW);

    private readonly object sync = new object();
    private readonly Dictionary<int, ChannelState> channels = new Dictionary<int, ChannelState>();
    private readonly Dictionary<long, ChannelState> byRoom = new Dictionary<long, ChannelState>();

    // ---------------------------------------------------------------------------------------------
    // The room's side (IRoomChat).
    // ---------------------------------------------------------------------------------------------

    public async Task<int> OpenAsync(long roomId, string roomName, int hostId)
    {
        int channelId;

        await using (var conn = await db.OpenAsync())
        {
            channelId = await conn.ExecuteScalarAsync<int>(
                "INSERT INTO chat_channels (room_id, name, description) VALUES (@roomId, @name, @description) RETURNING id",
                new { roomId, name = NameOf(roomId), description = roomName });
        }

        var channel = new ChannelState(channelId, roomId, NameOf(roomId), roomName);
        channel.RoomMembers.Add(hostId);
        channel.Joined[hostId] = null;

        lock (sync)
        {
            channels[channelId] = channel;
            byRoom[roomId] = channel;
        }

        pushChannelEvent(channel, hostId, "chat.channel.join");
        return channelId;
    }

    public async Task JoinedAsync(long roomId, int userId)
    {
        var channel = ofRoom(roomId);

        if (channel == null)
            return;

        await channel.Gate.WaitAsync();

        try
        {
            if (channel.Closed)
                return;

            bool joined;

            lock (sync)
            {
                channel.RoomMembers.Add(userId);
                joined = channel.Joined.TryAdd(userId, null);
            }

            if (joined)
                pushChannelEvent(channel, userId, "chat.channel.join");
        }
        finally
        {
            channel.Gate.Release();
        }
    }

    public async Task LeftAsync(long roomId, int userId, bool roomClosed)
    {
        var channel = ofRoom(roomId);

        if (channel == null)
            return;

        await channel.Gate.WaitAsync();

        List<int> parted = new List<int>();

        try
        {
            lock (sync)
            {
                channel.RoomMembers.Remove(userId);

                if (channel.Joined.Remove(userId))
                    parted.Add(userId);

                if (roomClosed)
                {
                    // The room is empty; anyone still listed is parted with it.
                    parted.AddRange(channel.Joined.Keys);
                    channel.Joined.Clear();
                    channel.RoomMembers.Clear();
                    channel.Closed = true;

                    channels.Remove(channel.Id);
                    byRoom.Remove(roomId);
                }
            }

            foreach (int parter in parted)
                pushChannelEvent(channel, parter, "chat.channel.part");
        }
        finally
        {
            channel.Gate.Release();
        }

        if (!roomClosed)
            return;

        try
        {
            await using var conn = await db.OpenAsync();
            await conn.ExecuteAsync("UPDATE chat_channels SET closed_at = now() WHERE id = @id AND closed_at IS NULL", new { id = channel.Id });
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[chat:{ChannelId}] Could not stamp the channel's close; the janitor closes its row at the next start.", channel.Id);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // The client's side (Endpoints/ChatEndpoints.cs).
    // ---------------------------------------------------------------------------------------------

    /// <summary><c>PUT chat/channels/{id}/users/{user}</c>: a player in the room (back) in its channel.</summary>
    public async Task<ChatChannelWire> JoinChannelAsync(long userId, long channelId)
    {
        var channel = await liveChannelAsync(channelId);
        await channel.Gate.WaitAsync();

        try
        {
            ensureOpen(channel);

            bool joined;

            lock (sync)
            {
                if (!channel.RoomMembers.Contains((int)userId))
                    throw new ChatRefusedException(StatusCodes.Status403Forbidden, NO_ACCESS_MESSAGE);

                joined = channel.Joined.TryAdd((int)userId, null);
            }

            if (joined)
                pushChannelEvent(channel, (int)userId, "chat.channel.join");

            return wireFor(channel, (int)userId);
        }
        finally
        {
            channel.Gate.Release();
        }
    }

    /// <summary>
    /// <c>DELETE chat/channels/{id}/users/{user}</c>: out of the channel, still in the room. Parting a
    /// channel one is not in, or one that has closed, changes nothing and is not an error, as osu-web: the
    /// client parts its room channel as it leaves the room's screen, which can come after the room itself
    /// has already taken it out.
    /// </summary>
    public async Task PartChannelAsync(long userId, long channelId)
    {
        var channel = ofChannel(channelId);

        if (channel == null)
        {
            if (await storedStateAsync(channelId) == StoredState.Missing)
                throw new ChatRefusedException(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE);

            return;
        }

        await channel.Gate.WaitAsync();

        try
        {
            bool parted;

            lock (sync)
                parted = channel.Joined.Remove((int)userId);

            if (parted)
                pushChannelEvent(channel, (int)userId, "chat.channel.part");
        }
        finally
        {
            channel.Gate.Release();
        }
    }

    /// <summary><c>GET chat/channels/{id}</c>: the channel and who is in it, for a member.</summary>
    public async Task<(ChatChannelWire Channel, long[] Users)> GetChannelAsync(long userId, long channelId)
    {
        var channel = await liveChannelAsync(channelId);

        lock (sync)
        {
            ensureOpen(channel);
            ensureJoinedForRead(channel, userId);
            return (wireFor(channel, (int)userId), channel.Joined.Keys.Select(u => (long)u).ToArray());
        }
    }

    /// <summary><c>chat/updates</c> presence: every open channel the player is in.</summary>
    public List<ChatChannelWire> PresenceOf(long userId)
    {
        lock (sync)
        {
            return channels.Values
                           .Where(c => c.Joined.ContainsKey((int)userId))
                           .OrderBy(c => c.Id)
                           .Select(c => wireFor(c, (int)userId))
                           .ToList();
        }
    }

    /// <summary><c>PUT chat/channels/{id}/mark-as-read/{message}</c>.</summary>
    public async Task MarkAsReadAsync(long userId, long channelId, long messageId)
    {
        var channel = await liveChannelAsync(channelId);

        lock (sync)
        {
            ensureOpen(channel);
            ensureJoinedForRead(channel, userId);

            // Never past the last message there is, and never backwards.
            long read = Math.Min(messageId, channel.LastMessageId ?? 0);
            long? current = channel.Joined[(int)userId];

            if (read > 0 && (current == null || read > current))
                channel.Joined[(int)userId] = read;
        }
    }

    /// <summary>
    /// <c>GET chat/channels/{id}/messages</c>: osu-web's paging. With <paramref name="since"/>, the oldest
    /// messages after it; otherwise the newest (before <paramref name="until"/>, if given). Oldest first
    /// either way, at most <see cref="MAX_HISTORY_LIMIT"/>.
    /// </summary>
    public async Task<List<ChatMessageWire>> MessagesAsync(long userId, long channelId, int? limit, long? since, long? until, string urlBase)
    {
        var channel = await liveChannelAsync(channelId);

        lock (sync)
        {
            ensureOpen(channel);
            ensureJoinedForRead(channel, userId);
        }

        await using var conn = await db.OpenAsync();
        return await PageAsync(conn, (int)channelId, limit, since, until, urlBase);
    }

    /// <summary>
    /// A page of a channel's stored messages in osu-web's paging, each with its sender: with
    /// <paramref name="since"/>, the oldest after it; otherwise the newest (before <paramref name="until"/>, if
    /// given). Oldest first either way, at most <see cref="MAX_HISTORY_LIMIT"/>. Every kind of channel pages so.
    /// </summary>
    internal static async Task<List<ChatMessageWire>> PageAsync(Npgsql.NpgsqlConnection conn, int channelId, int? limit, long? since, long? until, string urlBase)
    {
        int take = Math.Clamp(limit ?? MAX_HISTORY_LIMIT, 1, MAX_HISTORY_LIMIT);

        string sql = since != null
            ? message_sql + " AND m.id > @since ORDER BY m.id ASC LIMIT @take"
            : message_sql + " AND (@until::bigint IS NULL OR m.id < @until) ORDER BY m.id DESC LIMIT @take";

        var rows = (await conn.QueryAsync<MessageRow>(sql, new { channelId, since, until, take })).ToList();

        return rows.OrderBy(r => r.Id).Select(r => new ChatMessageWire
        {
            ChannelId = r.ChannelId,
            Content = r.Content,
            IsAction = r.IsAction,
            MessageId = r.Id,
            SenderId = r.UserId,
            Timestamp = new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)),
            Sender = UserWire.Compact(urlBase, r.UserId, r.Username, r.CountryCode, r.AvatarKey),
        }).ToList();
    }

    /// <summary>
    /// <c>POST chat/channels/{id}/messages</c>: stores the message and sends it to every member of the
    /// channel, the sender included (whose client swaps its local echo for it by <paramref name="uuid"/>).
    /// </summary>
    public async Task<ChatMessageWire> SendAsync(AuthedUser sender, long channelId, string? content, bool isAction, string? uuid, string urlBase)
    {
        var channel = await liveChannelAsync(channelId);
        await channel.Gate.WaitAsync();

        try
        {
            lock (sync)
            {
                ensureOpen(channel);

                if (!channel.Joined.ContainsKey((int)sender.Id))
                    throw new ChatRefusedException(StatusCodes.Status403Forbidden, NO_ACCESS_MESSAGE);
            }

            if (await restrictions.IsRestrictedAsync((int)sender.Id))
                throw new ChatRefusedException(StatusCodes.Status403Forbidden, RESTRICTED_MESSAGE);

            if (await silences.IsSilencedAsync(sender.Id))
                throw new ChatRefusedException(StatusCodes.Status403Forbidden, ChatSilences.SILENCED_MESSAGE);

            string text = Normalise(content);

            if (text.Length == 0)
                throw new ChatRefusedException(StatusCodes.Status422UnprocessableEntity, EMPTY_MESSAGE);

            if (LengthOf(text) > MESSAGE_LENGTH_LIMIT)
                throw new ChatRefusedException(StatusCodes.Status422UnprocessableEntity, TOO_LONG_MESSAGE);

            if (!SendLimiter.Allow(sender.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                throw new ChatRefusedException(StatusCodes.Status429TooManyRequests, RATE_LIMITED_MESSAGE);

            (long id, DateTime createdAt) stored;

            await using (var conn = await db.OpenAsync())
            {
                stored = await conn.QuerySingleAsync<(long, DateTime)>(
                    """
                    INSERT INTO chat_messages (channel_id, room_id, user_id, content, is_action)
                    VALUES (@channelId, @roomId, @userId, @text, @isAction)
                    RETURNING id, created_at
                    """,
                    new { channelId = channel.Id, roomId = channel.RoomId, userId = sender.Id, text, isAction });
            }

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

            int[] recipients;

            lock (sync)
            {
                if (channel.LastMessageId == null || stored.id > channel.LastMessageId)
                    channel.LastMessageId = stored.id;

                // The sender has read their own message, as osu-web marks it.
                channel.Joined[(int)sender.Id] = channel.LastMessageId;
                recipients = channel.Joined.Keys.ToArray();
            }

            var payload = new { messages = new[] { message }, users = new[] { senderWire } };

            foreach (int recipient in recipients)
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
        finally
        {
            channel.Gate.Release();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Rules.
    // ---------------------------------------------------------------------------------------------

    /// <summary>A room's channel name, as the game names it too (MatchChatDisplay). Was osu-web's "#lazermp_{room}" until migration 080.</summary>
    public static string NameOf(long roomId) => $"#mp_{roomId}";

    /// <summary>The text as stored: line breaks and other control characters folded to spaces, then trimmed.</summary>
    public static string Normalise(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return string.Empty;

        var builder = new StringBuilder(content.Length);

        foreach (char c in content)
            builder.Append(char.IsControl(c) ? ' ' : c);

        return builder.ToString().Trim();
    }

    /// <summary>A message's length as osu-web's <c>mb_strlen</c> counts it: Unicode code points.</summary>
    public static int LengthOf(string text) => text.EnumerateRunes().Count();

    // ---------------------------------------------------------------------------------------------
    // State.
    // ---------------------------------------------------------------------------------------------

    private ChannelState? ofRoom(long roomId)
    {
        lock (sync)
            return byRoom.GetValueOrDefault(roomId);
    }

    private ChannelState? ofChannel(long channelId)
    {
        if (channelId <= 0 || channelId > int.MaxValue)
            return null;

        lock (sync)
            return channels.GetValueOrDefault((int)channelId);
    }

    /// <summary>The open channel, or the refusal for one that has closed or never was.</summary>
    private async Task<ChannelState> liveChannelAsync(long channelId)
    {
        var channel = ofChannel(channelId);

        if (channel != null)
            return channel;

        throw await storedStateAsync(channelId) == StoredState.Closed
            ? new ChatRefusedException(StatusCodes.Status403Forbidden, CLOSED_MESSAGE)
            : new ChatRefusedException(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE);
    }

    /// <summary>For a channel not open in memory: whether its row says it closed, or there is none.</summary>
    private async Task<StoredState> storedStateAsync(long channelId)
    {
        if (channelId <= 0 || channelId > int.MaxValue)
            return StoredState.Missing;

        await using var conn = await db.OpenAsync();
        bool exists = await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM chat_channels WHERE id = @id AND type = 'MULTIPLAYER')", new { id = (int)channelId });

        // A row without a close stamp, not open here, is a channel whose room a restart took: closed too.
        return exists ? StoredState.Closed : StoredState.Missing;
    }

    private static void ensureOpen(ChannelState channel)
    {
        if (channel.Closed)
            throw new ChatRefusedException(StatusCodes.Status403Forbidden, CLOSED_MESSAGE);
    }

    /// <summary>Reading a channel one is not in answers as if it did not exist, as osu-web.</summary>
    private static void ensureJoinedForRead(ChannelState channel, long userId)
    {
        if (!channel.Joined.ContainsKey((int)userId))
            throw new ChatRefusedException(StatusCodes.Status404NotFound, NOT_FOUND_MESSAGE);
    }

    /// <summary>The channel as <paramref name="userId"/> sees it. Called under <see cref="sync"/>, or on a channel only this call holds.</summary>
    private static ChatChannelWire wireFor(ChannelState channel, int userId)
    {
        bool joined = channel.Joined.TryGetValue(userId, out long? lastRead);
        bool canMessage = joined && !channel.Closed;

        return new ChatChannelWire
        {
            ChannelId = channel.Id,
            Description = channel.Description,
            MessageLengthLimit = MESSAGE_LENGTH_LIMIT,
            Name = channel.Name,
            CurrentUserAttributes = new ChatChannelUserAttributesWire
            {
                CanMessage = canMessage,
                CanMessageError = canMessage ? null : NO_ACCESS_MESSAGE,
                LastReadId = lastRead,
            },
            LastReadId = lastRead,
            LastMessageId = channel.LastMessageId,
        };
    }

    private void pushChannelEvent(ChannelState channel, int userId, string eventName)
    {
        ChatChannelWire wire;

        lock (sync)
            wire = wireFor(channel, userId);

        sockets.Push(userId, eventName, wire);
    }

    /// <summary>A channel's messages with their senders; one written in Discord has user 0 (<see cref="DiscordChat"/>).</summary>
    private const string message_sql =
        """
        SELECT m.id, m.channel_id AS channelId, COALESCE(m.user_id, 0) AS userId, m.content, m.is_action AS isAction, m.created_at AS createdAt,
               COALESCE(u.username::text, m.discord_name) AS username, COALESCE(u.country_code, 'XX') AS countryCode, u.avatar_key AS avatarKey
        FROM chat_messages m
        LEFT JOIN users u ON u.id = m.user_id
        WHERE m.channel_id = @channelId AND m.hidden_at IS NULL
        """;

    private sealed record MessageRow(long Id, int ChannelId, long UserId, string Content, bool IsAction, DateTime CreatedAt, string Username, string CountryCode, string? AvatarKey);

    private enum StoredState
    {
        Missing,
        Closed,
    }

    /// <summary>
    /// One open channel. <see cref="RoomMembers"/> is who is in the room; <see cref="Joined"/> is who of
    /// them is in the channel, with the last message each has read. Both, and <see cref="Closed"/> and
    /// <see cref="LastMessageId"/>, change only under the service's lock; <see cref="Gate"/> orders a send
    /// against the close, so a message is never stored into a channel that has closed.
    /// </summary>
    private sealed class ChannelState(int id, long roomId, string name, string description)
    {
        public readonly int Id = id;
        public readonly long RoomId = roomId;
        public readonly string Name = name;
        public readonly string Description = description;
        public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        public readonly HashSet<int> RoomMembers = new HashSet<int>();
        public readonly Dictionary<int, long?> Joined = new Dictionary<int, long?>();

        public bool Closed;
        public long? LastMessageId;
    }
}

/// <summary>
/// At start, closes the rows of every room channel a previous run left open: a restart ends every room,
/// and with it its chat (<see cref="RoomChat"/>). Public channels and private conversations stay open.
/// Never fails the start.
/// </summary>
public sealed class RoomChatJanitor(Db db, ILogger<RoomChatJanitor> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = await db.OpenAsync(cancellationToken);
            int closed = await conn.ExecuteAsync("UPDATE chat_channels SET closed_at = now() WHERE closed_at IS NULL AND type = 'MULTIPLAYER'");

            if (closed > 0)
                logger.LogInformation("Closed {Count} room chat channel(s) left open by the previous run.", closed);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not close the room chat channels left open by the previous run.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Registers chat: the notifications socket registry, room chat and its janitor, public channels and private messages, and silences.</summary>
public static class RoomChatExtensions
{
    public static IServiceCollection AddRoomChat(this IServiceCollection services)
    {
        services.AddSingleton<NotificationSockets>();
        services.AddSingleton<ChatSilences>();
        services.AddSingleton<RoomChat>();
        services.AddSingleton<GlobalChat>();
        services.AddSingleton<DiscordChat>();
        services.AddSingleton<IRoomChat>(sp => sp.GetRequiredService<RoomChat>());
        services.AddHostedService<RoomChatJanitor>();
        return services;
    }
}
