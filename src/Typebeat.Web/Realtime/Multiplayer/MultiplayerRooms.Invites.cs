using Typebeat.Web.Auth;

namespace Typebeat.Web.Realtime.Multiplayer;

/// <summary>
/// Invites, the game's server's <c>MultiplayerHub.InvitePlayer</c> and <c>ServerMultiplayerRoom.InvitePlayer</c>:
/// a player in a room invites another user, who is sent the client's <c>Invited</c> callback on the
/// multiplayer hub with the inviter, the room and its password (as upstream carries it, so the
/// invitation joins a locked room as it is). The invited user must exist, must not be restricted,
/// must not be in the room already, and the room must have a place for them. This server has no
/// blocks and no friends-only setting, so anyone may be invited; the invites a player sends are rate
/// limited instead (<see cref="InviteLimiter"/>). An invite to a user with no multiplayer connection
/// goes nowhere and is not an error, as upstream: telling the inviter would show them who is online,
/// which only presence may.
/// </summary>
public sealed partial class MultiplayerRooms
{
    public const string INVITED_USER_MISSING_MESSAGE = "User does not exist.";

    /// <summary>The game's server's words for an invite to a restricted user.</summary>
    public const string INVITED_USER_RESTRICTED_MESSAGE = "Can't perform that action on a restricted user.";

    public const string INVITED_USER_IN_ROOM_MESSAGE = "User is already in the room.";

    /// <summary>The game's server's words for an invite to a room with no place for the invited user.</summary>
    public const string INVITED_USER_INELIGIBLE_MESSAGE = "Player is not eligible to join this room.";

    /// <summary>The invites each player may send (<see cref="MultiplayerRules.INVITES_PER_WINDOW"/> per <see cref="MultiplayerRules.INVITE_WINDOW"/>).</summary>
    public FixedWindowLimiter InviteLimiter { get; init; } = new FixedWindowLimiter(MultiplayerRules.INVITES_PER_WINDOW, MultiplayerRules.INVITE_WINDOW);

    public Task InvitePlayerAsync(int userId, string connectionId, int invitedUserId) => withRoomAsync(userId, connectionId, async room =>
    {
        if (!InviteLimiter.Allow(userId.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            throw new InvalidStateException(MultiplayerRules.INVITE_RATE_REFUSAL);

        if (room.Find(invitedUserId) != null)
            throw new InvalidStateException(INVITED_USER_IN_ROOM_MESSAGE);

        if (!await store.UserExistsAsync(invitedUserId))
            throw new InvalidStateException(INVITED_USER_MISSING_MESSAGE);

        if (await restrictions.IsRestrictedAsync(invitedUserId))
            throw new InvalidStateException(INVITED_USER_RESTRICTED_MESSAGE);

        if (room.Settings.MaxParticipants is byte limit && room.Users.Count >= limit)
            throw new InvalidStateException(INVITED_USER_INELIGIBLE_MESSAGE);

        if (fanout.User(invitedUserId) is { } invited)
            await invited.Invited(userId, room.Id, room.Settings.Password);

        logger.LogInformation("[room:{RoomId}] User {UserId} invited user {InvitedUserId}.", room.Id, userId, invitedUserId);
    });
}
