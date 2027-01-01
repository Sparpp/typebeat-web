using Newtonsoft.Json;

namespace Typebeat.Web.Wire;

/// <summary>
/// A chat channel as osu-web's <c>ChannelTransformer</c> sends it with its listing includes (join,
/// <c>chat/updates</c> presence, <c>chat/channels/{id}</c>, and the <c>chat.channel.join</c> and
/// <c>chat.channel.part</c> socket events), read by the game into its <c>Online/Chat/Channel.cs</c>. <c>type</c>
/// is osu-web's name for a room's channel (<c>MULTIPLAYER</c>), a public one (<c>PUBLIC</c>) or a private
/// conversation (<c>PM</c>). <c>users</c> lists the two players of a private conversation and is empty
/// otherwise, as osu-web lists users on private message channels only; the game tells its conversations
/// apart by them.
/// </summary>
public sealed class ChatChannelWire
{
    public const string MULTIPLAYER = "MULTIPLAYER";
    public const string PUBLIC = "PUBLIC";
    public const string PM = "PM";

    [JsonProperty("channel_id")]
    public long ChannelId { get; init; }

    [JsonProperty("description")]
    public string Description { get; init; } = string.Empty;

    [JsonProperty("icon")]
    public string? Icon { get; init; }

    [JsonProperty("message_length_limit")]
    public int MessageLengthLimit { get; init; }

    [JsonProperty("moderated")]
    public bool Moderated { get; init; }

    [JsonProperty("name")]
    public string Name { get; init; } = string.Empty;

    [JsonProperty("type")]
    public string Type { get; init; } = MULTIPLAYER;

    [JsonProperty("uuid")]
    public string? Uuid { get; init; }

    [JsonProperty("current_user_attributes")]
    public ChatChannelUserAttributesWire CurrentUserAttributes { get; init; } = new ChatChannelUserAttributesWire();

    [JsonProperty("last_read_id")]
    public long? LastReadId { get; init; }

    [JsonProperty("last_message_id")]
    public long? LastMessageId { get; init; }

    [JsonProperty("users")]
    public long[] Users { get; init; } = Array.Empty<long>();
}

/// <summary>osu-web's <c>current_user_attributes</c> include.</summary>
public sealed class ChatChannelUserAttributesWire
{
    [JsonProperty("can_list_users")]
    public bool CanListUsers { get; init; }

    [JsonProperty("can_message")]
    public bool CanMessage { get; init; }

    [JsonProperty("can_message_error")]
    public string? CanMessageError { get; init; }

    [JsonProperty("last_read_id")]
    public long? LastReadId { get; init; }
}

/// <summary>
/// A message as osu-web's <c>MessageTransformer</c> sends it, read by the game into its
/// <c>Online/Chat/Message.cs</c>. <c>sender</c> rides along where osu-web includes it (the message
/// history and the answer to a post); the socket event carries the senders beside the messages
/// instead. <c>uuid</c> is the client's own deduplication key, relayed on the answer to its post and on
/// the socket event, and absent from the history, as osu-web stores none.
/// </summary>
public sealed class ChatMessageWire
{
    [JsonProperty("channel_id")]
    public long ChannelId { get; init; }

    [JsonProperty("content")]
    public string Content { get; init; } = string.Empty;

    [JsonProperty("is_action")]
    public bool IsAction { get; init; }

    [JsonProperty("message_id")]
    public long MessageId { get; init; }

    [JsonProperty("sender_id")]
    public long SenderId { get; init; }

    [JsonProperty("timestamp")]
    public DateTimeOffset Timestamp { get; init; }

    [JsonProperty("type")]
    public string Type => IsAction ? "action" : "plain";

    [JsonProperty("uuid", NullValueHandling = NullValueHandling.Ignore)]
    public string? Uuid { get; init; }

    [JsonProperty("sender", NullValueHandling = NullValueHandling.Ignore)]
    public ScoreUserWire? Sender { get; init; }
}
